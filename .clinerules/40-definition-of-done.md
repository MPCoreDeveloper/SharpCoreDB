# A project is finished only when Sonar is green (owner directive, 2026-12-12)

Applies to every session, every milestone and every repository these rules are loaded in. No `paths:`
frontmatter on purpose: this rule is always in force. It is additive to `00-bug-fix-duty.md` and
`30-issue-closure.md` — those say when a defect is fixed and when a report may be closed; this one says
when the work itself is done.

## The rule

A feature, a milestone, a release or "the project" is **not finished** while the Sonar quality gate is
red, however green the build, the suites and the smoke test are. Sonar is not a dashboard next to CI; it
is one of the gates, and it is the one that judges what the tests do not: a new vulnerability, an
unreviewed security hotspot, a duplicated block on new code, a rating that dropped.

**Green means all five, read on the branch or PR that is being called done:**

1. `api/qualitygates/project_status` → `status = "OK"`, with **every** condition `OK` — not "OK except
   `new_security_rating`".
2. `security_rating`, `reliability_rating` and `maintainability_rating` are **1 (A)** on that branch.
3. **0 open `VULNERABILITY`** findings on the project.
4. Every open `SECURITY_HOTSPOT` carries a review decision — `REVIEWED`/safe, or a finding with a reason.
5. Any finding that stays open is `ACCEPTED` or `FALSE-POSITIVE` **with the reasoning written down** in
   `docs/quality/SONAR_AND_COVERAGE.md`, naming the rule, the file and why the sink is safe.

A red gate blocks "done", not the merge discussion: the fix belongs in the same session that found it
(`00-bug-fix-duty.md`). If only the owner can clear it — a project-administration right the API token
does not carry — say so explicitly, with the finding ids, and mark it `BLOCKED`; never call the
project finished on a finding that is merely not-yet-read.

## How to read the gate (no secrets needed for the public gate)

```powershell
# Default branch: the verdict and every condition behind it.
(Invoke-RestMethod 'https://sonarcloud.io/api/qualitygates/project_status?projectKey=MPCoreDeveloper_SharpCoreDB').projectStatus |
  Select-Object status, @{ n = 'conditions'; e = { $_.conditions | ForEach-Object { "$($_.metricKey)=$($_.actualValue) [$($_.status)]" } } }

# Open findings: total, and the vulnerabilities with file and line.
(Invoke-RestMethod 'https://sonarcloud.io/api/issues/search?componentKeys=MPCoreDeveloper_SharpCoreDB&resolved=false&ps=1').total

Invoke-RestMethod 'https://sonarcloud.io/api/issues/search?componentKeys=MPCoreDeveloper_SharpCoreDB&resolved=false&types=VULNERABILITY&ps=100' |
  Select-Object -ExpandProperty issues |
  Select-Object rule, severity, component, @{ n = 'line'; e = { $_.textRange.startLine } }, message

# The new-code window the gate actually judges (this is what fails a PR).
Invoke-RestMethod 'https://sonarcloud.io/api/issues/search?componentKeys=MPCoreDeveloper_SharpCoreDB&resolved=false&sinceLeakPeriod=true&ps=200'
```

A pull request is read by appending `&pullRequest=<number>` to those calls, and its gate is
`.../api/qualitygates/project_status?projectKey=MPCoreDeveloper_SharpCoreDB&pullRequest=<number>` — the
only way to see the verdict **before** the merge. The gate on `master` can only be read after the push
that carries the fix, because automatic analysis runs on the pushed commit: a green PR is the evidence
that ships, a green `master` is the confirmation.

## When it is red

- **A finding is a defect until it is proven otherwise.** Read the code at the reported site, then fix
  the cause — in the same session.
- **Fix the sink, not the label.** The two routes that look like shortcuts do not work under SonarCloud
  automatic analysis and have already cost sessions: `sonar.issue.ignore.multicriteria` in
  `sonar-project.properties` is inert, and so are `// NOSONAR:<rule>` comments; the server-side security
  analyzer also does not honour Roslyn `[SuppressMessage]` on the taint rules. What works is removing
  the sink — no `File.Exists` probe on a caller-supplied path, no directory enumeration on the storage
  root, one reviewed I/O helper instead of five — or, when only a project administrator can act, a
  `false positive` transition with the justification attached.
- **Never get green by weakening a guarantee**: no disabling encryption, no trading durability, no
  loosening a test, no excluding a file from analysis to hide a real finding.
- A false positive that cannot be removed in code is recorded with **evidence** (the issue id, the rule,
  the flow, why the taint source is the host) in `docs/quality/SONAR_AND_COVERAGE.md` before it is
  transitioned, so the next session does not re-litigate it.

## The second gate: the reference (owner decision, 2026-12-26 — outside review appendix G, issue #986)

Sonar judges what the tests do not; it cannot tell a wrong answer from a right one. For a database engine the gate that
matters most is the comparison with the reference, and it carries the same weight as the Sonar gate:

- the issue carries the **acceptance block** — invariants (what must never happen) and reference rows
  (`# | statement, with the state it runs in | reference result | test name`), the reference being live SQLite 3.x,
  PostgreSQL 18 or SQL Server where they apply;
- **a row without a test name is not done**, and a test that contradicts a row is a defect in the test, not in the
  reference;
- anything that keeps state outside the rows (an index, a cache, a counter) answers the **state checklist** on both
  layouts: after COMMIT / ROLLBACK / ROLLBACK TO a savepoint · a second transaction after a ROLLBACK · read inside the
  transaction that wrote it · after CREATE, ALTER or DROP TABLE in the same transaction · after close and reopen ·
  closed, or killed, inside a transaction;
- the fix answers the **sibling checklist** in the commit message (`00-bug-fix-duty.md`);
- and a **fresh session** that did not write the change takes the acceptance block, the design and the public API — not
  the code — and tries to make an invariant fail, before the work is called done (the review's recommendation 7: a lost
  update in the multi-writer mode was found that way, by a session that began with no knowledge of the engine).

## The loop (report §5.3) — in this order, not in a different one

- [ ] the invariant and the state checklist are written in the issue **before** the code;
- [ ] the sequence generator (`SqliteSequenceOracleTests`, #983) runs for a minute with the new feature's statements
      added to its alphabet — the seed and the shortened failing sequence are the reproducer if it fails;
- [ ] the fresh session above has tried to break the invariant, and what it found — or that it found nothing — is in
      the issue before the verdict is written.

The block, the state checklist and the sibling checklist are the review's own appendix G, adopted verbatim; the issue
templates carry the first two (`.github/ISSUE_TEMPLATE/bug_report.md`, `feature_request.md`), the spec template carries
the same two for a planned feature (`.specify/templates/spec-template.md`), and the sibling checklist lives in the fix
rule (`.clinerules/00-bug-fix-duty.md`).

## Evidence

Every entry that claims "done" carries: the gate read (status plus the condition that was failing and its
value before and after), the findings that were fixed with their ids and the sink that was removed, the
suites that were run, and — when the verdict could only be read on a PR — the PR number. In the
performance worklog that goes in the `Verdict:` line; for user-visible behaviour it also goes into
`docs/CHANGELOG.md`.
