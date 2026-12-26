# Specification Quality Checklist: SQL/JSON in SharpCoreDB (epic #959)

**Purpose**: validate specification completeness and quality before implementation starts
**Created**: 2026-12-26
**Feature**: [spec.md](../spec.md)

## Content Quality

- [x] The problem is evidenced from the repository (`CONFORMANCE.md:43/51`, `tests/Probes/Sqlite/README.md:61`,
      `SqlFunctionNames.cs:192`, 0 hits for every JSON name) rather than asserted
- [x] The feasibility is evidenced from the engine's hooks (`SqlFunctions.cs:276`, `EnhancedSqlParser.Select.cs:791/1025`,
      `AstExecutor.Window.cs:294`, `SqlParser.SchemaTables.cs:30-60`, `SqliteOracleHarness.cs:70/161`)
- [x] The tiers name what is cheap (functies, aggregaten), what is medium (JSONPath) and what is a design (table-valued,
      path indexes)
- [x] All mandatory sections completed (problem statement, decisions, requirements, scenarios, acceptance, non-goals,
      risks, references)

## Requirement Completeness

- [x] No `[NEEDS CLARIFICATION]` markers remain - the nine open questions are decided in §3 (D1–D9)
- [x] Requirements are testable and unambiguous (each FR names its issue, its oracle and its test class)
- [x] Success criteria are measurable (SC-1..SC-7: case counts, oracle-verified rows, error texts, conformance row)
- [x] Acceptance scenarios are concrete SQL (see `contracts/json-surface.md` and `quickstart.md`)
- [x] Edge cases identified (malformed JSON and its error text, missing path per profile, `json()` wrapper verbatim,
      NULL vs JSON null, `[#]` / `[#-n]`, empty group aggregates, `IS JSON` on `''`, duplicate keys, correlated
      `json_each`, `JSON_TABLE` `EMPTY ON ERROR`)
- [x] Scope is bounded (§6: Postgres `jsonb` and operators, `FOR JSON`, JSON Schema, JSON Patch beyond RFC 7396,
      full-text over JSON, EF provider changes)
- [x] Dependencies and assumptions identified (live SQLite oracle already present; SQL Server 2022 container for the
      T-SQL expectations; no new `DataType`; the EF rows of #951 unblock only through this epic)

## Feature Readiness

- [x] Every functional requirement maps to a child issue (#952–#958) and a task in `tasks.md`
- [x] User scenarios cover the primary flows (read, write, aggregate, table-valued, T-SQL, ANSI, path index)
- [x] Feature meets the measurable outcomes by construction (the oracle and the probe are the measurements)
- [x] Ordering and dependencies are explicit (#953 first; #952/#954 after it; #956/#955 next; #958 needs #954+#956;
      #957 last)

## Notes

- This delivery is a **plan and issues only** (owner instruction 2026-12-26): `tasks.md` phase 1 is checked, the rest is
  open and owned by the GitHub issues.
- Tiers 0–1b + 2 are what unblocks the EF Core 11 `ToJson()` / `EF.Functions.JsonPathExists` / collection `Contains`
  rows; tier 4 is what unblocks JSON indexes (`HasIndex("Contact.Address.City")`).
