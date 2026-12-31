# Contributing to SharpCoreDB

Thank you for your interest in contributing to SharpCoreDB! We welcome contributions from the community.

## Code of Conduct

By participating in this project, you agree to abide by our code of conduct. Please be respectful and constructive in your interactions.

## How to Contribute

### Reporting Bugs

If you find a bug, please create an issue on GitHub with:
- A clear title and description
- Steps to reproduce the issue
- Expected vs actual behavior
- Your environment (OS, .NET version, etc.)
- Any relevant code snippets or error messages
- For SQL or transaction behaviour, the **Acceptance** section of the issue template: the invariant (what must never
  happen) and the reference row (the statement with the state it runs in, and the result from live SQLite 3.x,
  PostgreSQL 18 or SQL Server). A row with a reference result is what makes the fix one pass.

### Suggesting Features

Feature suggestions are welcome! Please create an issue with:
- A clear description of the feature
- Use cases and benefits
- Any implementation ideas you have
- For a feature that keeps state outside the rows (an index, a cache, a counter), the template's **Acceptance** and
  **State checklist**: the invariants, the reference rows, and the six transaction states to answer on both layouts

### Pull Requests

1. **Fork the repository** and create a new branch from `master`
2. **Make your changes** following our coding standards
3. **Add tests** for new functionality
4. **Update documentation** if needed
5. **Ensure all tests pass** — build and run the MTP test host (see Development Setup; `dotnet test` is not supported in this repo)
6. **Submit a pull request** with a clear description

#### Branch Naming Convention
- `feature/your-feature-name` for new features
- `fix/issue-description` for bug fixes
- `docs/description` for documentation updates

## Development Setup

### Prerequisites
- .NET 11 SDK or later
- Git
- A code editor (Visual Studio 2026, VS Code, or Rider)

### Getting Started

```bash
# Clone your fork
git clone https://github.com/YOUR-USERNAME/SharpCoreDB.git
cd SharpCoreDB

# Add upstream remote
git remote add upstream https://github.com/MPCoreDeveloper/SharpCoreDB.git

# Restore dependencies
dotnet restore

# Build the solution
dotnet build

# Run tests (dotnet test is NOT supported in this repo -- see the note below)
dotnet build tests/SharpCoreDB.Tests/SharpCoreDB.Tests.csproj -c Release -f net11.0
tests/SharpCoreDB.Tests/bin/Release/net11.0/SharpCoreDB.Tests.exe -filterVSTest "Category!=Debug&Category!=Manual&Category!=Performance"

# Run benchmarks (optional)
cd tests/SharpCoreDB.Benchmarks
dotnet run -c Release
```

> **Why not `dotnet test`?** xUnit v3 runs on Microsoft.Testing.Platform, which rejects the VSTest
> target on .NET 10 SDK and later, so `dotnet test` fails with a *"Testing with VSTest target is no
> longer supported"* error. Build the test project, then run its MTP host executable directly — it
> accepts the same VSTest filter expression (`-filterVSTest`) and can write TRX with `-result-trx`.

## Project Structure

```
SharpCoreDB/
├── src/                          # Source code
│   ├── SharpCoreDB/              # Core library
│   ├── SharpCoreDB.Extensions/   # Extension methods
│   ├── SharpCoreDB.Data.Provider/# ADO.NET provider
│   ├── SharpCoreDB.EntityFrameworkCore/ # EF Core provider
│   └── SharpCoreDB.Serilog.Sinks/# Serilog sink
├── tests/                        # Tests
│   ├── SharpCoreDB.Tests/        # Unit tests
│   ├── SharpCoreDB.Benchmarks/   # Performance benchmarks
│   └── SharpCoreDB.Profiling/    # Profiling tools
└── tools/                        # Tools and utilities
    ├── SharpCoreDB.Demo/         # Demo application
    └── SharpCoreDB.DebugBenchmark/ # Debug benchmarking
```

> **Note:** the graphical UI (formerly `tools/SharpCoreDB.Viewer` and `tools/SharpCoreDB.WebViewer`) has
> moved to the standalone repo **[MPCoreDeveloper/SCDMS](https://github.com/MPCoreDeveloper/SCDMS)**.

## Coding Standards

### General Guidelines
- Follow the existing code style
- Use meaningful variable and method names
- Add XML documentation comments for public APIs
- Keep methods focused and concise
- Write unit tests for new functionality

### C# Style Guide
- Use C# 15 features where appropriate
- Follow .NET naming conventions
- Use `var` for local variables when type is obvious
- Place braces on new lines (Allman style)
- Use `_camelCase` for private fields (optional, follow existing pattern)

### Performance Considerations
- SharpCoreDB is performance-focused. Consider:
  - Memory allocations (use `Span<T>` and `stackalloc` where appropriate)
  - SIMD optimizations for data-parallel operations
  - Async/await for I/O operations
  - Benchmark critical paths

### Testing
- Write unit tests for all new functionality
- Aim for high code coverage
- Test edge cases and error conditions
- Use descriptive test names: `MethodName_StateUnderTest_ExpectedBehavior`

Example:
```csharp
[Fact]
public void Insert_WithValidData_ReturnsSuccess()
{
    // Arrange
    var db = CreateTestDatabase();
    
    // Act
    var result = db.Insert("users", new { id = 1, name = "Test" });
    
    // Assert
    Assert.True(result.Success);
}
```

## Commit Messages

Write clear commit messages:
- Use present tense ("Add feature" not "Added feature")
- First line: brief summary (50 chars or less)
- Add details in the body if needed
- Reference issues: "Fixes #123" or "Relates to #456"

Example:
```
Add SIMD optimization for SUM aggregation

Implement AVX2 and SSE2 vectorized paths for integer
summation, providing 8x-16x speedup over scalar code.

Fixes #123
```

## Documentation

- Update README.md for significant features
- Add XML documentation for public APIs
- Update CHANGELOG.md for all changes
- Consider adding examples for new features

## Definition of Done

A change, a milestone or a release is **done** only when all of the following hold — a green build alone is not it:

1. The change is covered by a test that would have failed before it, and the suites around it are green.
2. `docs/CHANGELOG.md` (and the manual, when behaviour is user-visible) describes what changed.
3. **The SonarCloud quality gate is green.** Every condition `OK`, `security` / `reliability` /
   `maintainability` at **A**, **0 open vulnerabilities**, every security hotspot reviewed. A finding that is a
   genuine false positive is transitioned with its justification and recorded in
   [`quality/SONAR_AND_COVERAGE.md`](quality/SONAR_AND_COVERAGE.md).

Read the gate yourself; the project is public, so no token is needed:

```powershell
(Invoke-RestMethod 'https://sonarcloud.io/api/qualitygates/project_status?projectKey=MPCoreDeveloper_SharpCoreDB').projectStatus |
  Select-Object status, @{ n = 'conditions'; e = { $_.conditions | ForEach-Object { "$($_.metricKey)=$($_.actualValue) [$($_.status)]" } } }

(Invoke-RestMethod 'https://sonarcloud.io/api/issues/search?componentKeys=MPCoreDeveloper_SharpCoreDB&resolved=false&types=VULNERABILITY&ps=100').issues |
  Select-Object rule, severity, component, @{ n = 'line'; e = { $_.textRange.startLine } }, message
```

On a pull request, append `&pullRequest=<number>` — that is the verdict the merge will be judged by, and it is the
only one you can read before the merge. The mechanics (and the routes that do **not** work under automatic
analysis) are in `.clinerules/40-definition-of-done.md`.

## Release Process

Releases are managed by maintainers. A release is **not finished until its container image is published**,
and since 2026-12-04 that happens automatically — the image is part of the release, not a follow-up step:

1. Update `CHANGELOG.md` (`## [Unreleased]` becomes the released section).
2. Update `<Version>` in every `src/**/*.csproj` and `SharpCoreDBVersion` in `Directory.Packages.props`.
3. Merge to `master`. A green `CI/CD Pipeline` run on `master` then publishes, with no manual step:
   - the NuGet packages (`.github/workflows/publish.yml`);
   - the server container `ghcr.io/mpcoredeveloper/sharpcoredb-server:<version>` and `:latest` for
     `linux/amd64` + `linux/arm64` (`.github/workflows/docker-publish.yml`) — it reads `<Version>` from
     `src/SharpCoreDB.Server/SharpCoreDB.Server.csproj` and skips the build when GHCR already has the tag,
     so a release publishes an image and every other master push costs one registry call.
4. Optionally create a `v<version>` Git tag for the release page. A tag republishes the same image, but the
   image no longer depends on it: `2.2.0`, `2.2.1`, `2.3.0` and `2.3.1` were published to NuGet.org without
   a tag, and that is exactly why GHCR answered `latest` = `2.1.4` for three releases.

For a timed release (for example a New Year release), prepare the version-bump commit as a pull request titled
exactly `Release <version>` and leave it open once its CI and SonarCloud checks are green. The
[`Scheduled Release`](../.github/workflows/scheduled-release.yml) workflow runs on its schedule (23:00 UTC on
31 December = 00:00 CET on 1 January), verifies that the matching release PR is green, merges it with a merge
commit, creates the `v<version>` tag and GitHub release from the `CHANGELOG.md` section, and dispatches
`publish.yml` and `docker-publish.yml` with the explicit version. It can also be dispatched manually with the
same `version` input for recovery or a rescheduled release. GitHub schedules can start several minutes late, so
keep the release PR ready before the window.

Verify the artifact a consumer would pull:

```bash
docker pull ghcr.io/mpcoredeveloper/sharpcoredb-server:<version>
docker run --rm --entrypoint cat ghcr.io/mpcoredeveloper/sharpcoredb-server:<version> /app/.project-version
```

That must print the released version. The Dockerfile refuses a build whose `VERSION` disagrees with the
project file, and the workflow reads both the `org.opencontainers.image.version` label and the in-image
version back after the push. `pwsh scripts/validate-docker-workflow.ps1` exercises the tag/version logic
locally, and the ubuntu CI leg runs the same script — so a change that stops a release from producing its
image fails CI rather than leaving GHCR quietly behind.

## Questions?

Feel free to:
- Open an issue for questions
- Join discussions in existing issues
- Contact the maintainers

## License

By contributing, you agree that your contributions will be licensed under the MIT License.

---

Thank you for contributing to SharpCoreDB! 🚀
