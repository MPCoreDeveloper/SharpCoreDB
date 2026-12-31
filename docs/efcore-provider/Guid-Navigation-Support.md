# Guid Key + Navigation Support in SharpCoreDB.EntityFrameworkCore (Resolved)

**Status:** ✅ Resolved — native `Include` and navigation filters work with Guid keys
**Last Updated:** 2026-12-31

---

## Overview

This document records the resolution of Guid-key navigation support in the `SharpCoreDB.EntityFrameworkCore` provider.
The provider supports the common EF Core patterns when entities use **Guid** (or other non-integer) primary keys,
including:

- `.Include(x => x.Navigation)`
- `.Where(x => x.Navigation.Any(...))`
- `.Contains<Guid>()` filters
- Both normal `Include` and `AsSplitQuery()` strategies

## Historical problem (resolved)

In version 1.9.0 the following pattern could fail or produce incorrect results when the principal entity used a `Guid` primary key:

```csharp
await dbContext.Companies
    .Include(c => c.Vacancies)
    .Where(c => c.Vacancies.Any(v => v.IsActive))
    .OrderBy(c => c.Name)
    .ToListAsync();
```

**Symptoms:**
- `Invalid column ordinal` exceptions during materialization
- `FormatException` (e.g., trying to convert Title strings to Boolean)
- `Where(...Any())` returning zero results even when data exists

**Root cause:** incomplete/fragile handling in `SharpCoreDBDataReader` and query result shaping when EF Core generated JOINs or split queries for navigation properties on Guid-keyed entities. It was a SharpCoreDB provider issue, not an EF Core bug.

## Current Status (resolved)

| Area | Status | Notes |
|---|---|---|
| Basic CRUD with Guid keys | ✅ Working | `TestGuidEntity` tests pass |
| Simple `Include` (no filter) | ✅ Working | Native Include materialization |
| `Include` + `Where(...Any())` | ✅ Working | `GuidKeys_IdealIncludeAndAnyPattern_NowWorks` |
| `AsSplitQuery()` + Guid | ✅ Working | `GuidKeys_IdealIncludeAndAnyPattern_AsSplitQuery_NowWorks` |
| `Contains<Guid>()` | ✅ Working | Guid parameters normalized to `"D"` text |
| Data Reader (`SharpCoreDBDataReader`) | ✅ Hardened | Defensive ordinal resolution and Guid materialization |

## Related Code & Tests

- **Regression tests:** `tests/SharpCoreDB.EntityFrameworkCore.Tests/Integration/CompleteExampleIntegrationTests.cs`
  (`TestCompany`, `TestVacancy`, `TestCompanyVacancyDbContext`, `GuidKeys_IdealIncludeAndAnyPattern_NowWorks`,
  `GuidKeys_IdealIncludeAndAnyPattern_AsSplitQuery_NowWorks`)
- **Reader tests:** `tests/SharpCoreDB.EntityFrameworkCore.Tests/Storage/SharpCoreDBDataReaderTests.cs`
- **Concurrency tokens:** `tests/SharpCoreDB.EntityFrameworkCore.Tests/ConcurrencyTokenTests.cs`
- **Seed data:** `tests/companies.vacancies.seed.json`
- **Two-query helper (optional example):** `tests/SharpCoreDB.EntityFrameworkCore.Tests/Integration/CompanyVacancyRepository.cs`

## Implementation Plan (delivered)

### High-Level Phases

1. **Phase 1 – Data Reader Hardening** (Priority)
   - Preserve original column keys (stop destructive normalization)
   - Build rich `name → ordinal` lookup with multiple fallbacks
   - Make `GetBoolean`, `GetGuid`, `GetValue` extremely defensive during Include shaping
   - Add unit tests for reader with simulated Include-shaped rows

2. **Phase 2 – Navigation / Include Result Shaping**
   - Investigate how query results are produced for EF Core `Include` SQL
   - Ensure stable column counts and ordinals for child entities
   - Improve support for both single-result-set and split-query paths

3. **Phase 3 – Guid-Specific Improvements**
   - Reliable `Contains<Guid>` / `IN` list handling
   - Proper Guid parameter and value conversion in relationship scenarios

4. **Phase 4 – Testing & Validation**
   - Promote existing Guid Company/Vacancy tests to use the **ideal** one-liner pattern
   - Add more complex cases (filtered Includes, multiple navigations, deep graphs)
   - Run against real seed data

5. **Phase 5 – Documentation & Release** — completed: the EF Core provider README documents the supported patterns,
   the dedicated Guid-key navigation section is in place, and the old workarounds are no longer required.

## Progress Log

| Date       | Phase | Action | Status | Notes |
|------------|-------|--------|--------|-------|
| 2025-02-28 | -     | Bug reported + reproduction tests added | ✅ | `GetActiveWithVacanciesAsync_GuidKey_*` tests created |
| 2025-02-28 | -     | Defensive improvements to reader | ✅ | Initial hardening; completed by the native Guid/Include fixes listed below |
| 2025-02-28 | -     | This tracking document created | ✅ | `docs/efcore-provider/Guid-Navigation-Support.md` |
| 2025-02-28 | Phase 1 | Reader hardening + best-match ordinal logic | ✅ | No more hard crashes on Include |
| 2025-02-28 | Root Cause | Identified in `BuildParameterDictionary` (missing Guid normalization) | ✅ | Guid FKs were not persisted as strings |
| 2025-02-28 | Fix Applied | `Guid g => g.ToString("D")` normalization in EF Command | ✅ | Ideal pattern now works |
| 2025-02-28 | Proper Fix | Guid mapped as text-backed with ValueConverter support | ✅ Done | `GuidKeys_IdealIncludeAndAnyPattern_NowWorks` and `_AsSplitQuery_NowWorks` pass |
| 2026-12-31 | Documentation audit | Resolved state recorded; stale workaround guidance removed | ✅ Done | This page now describes current behavior |

## Supported patterns

The native EF Core patterns work directly for Guid keys (`Include`, filtered navigation `Any()`, `Contains<Guid>()`
and `AsSplitQuery()`). The separate-query helper in `CompanyVacancyRepository.GetActiveWithVacanciesAsync()` is a
valid alternative when a caller explicitly prefers two separate queries.

## Acceptance Criteria (met)

- The ideal pattern returns correct results with Guid keys.
- No `Invalid column ordinal` or type conversion errors during Include materialization.
- Both `Include` and `AsSplitQuery()` paths are stable.
- Tests using the clean one-liner pass in CI.
- The native one-liner is the supported route for Guid navigation queries.

## Related Issues / PRs

- Test file: `CompleteExampleIntegrationTests.cs`
- Also covered by the #1168–#1222 sweep (EF Core concurrency tokens, #1219), merged in PR #1225.

---

**Owner:** SharpCoreDB Team  
**Status:** Resolved and regression-tested

---

*This document is the single source of truth for tracking progress on Guid + Navigation support in the EF Core provider.*
