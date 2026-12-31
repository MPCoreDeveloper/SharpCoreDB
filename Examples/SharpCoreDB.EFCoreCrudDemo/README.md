# SharpCoreDB EF Core Full CRUD Demo

This is a **runnable console application** that demonstrates a complete end-to-end CRUD workflow using:

- SharpCoreDB.EntityFrameworkCore provider
- Guid primary keys and foreign keys
- Relationship reading with the two-query helper pattern (a clear alternative to native `Include`; native `Include` + filtered navigation queries and `AsSplitQuery()` for Guid keys are also supported by the provider and covered by the EF Core tests)

## What it does

1. Loads the real dataset from `companies.vacancies.seed.json` (Delta Logistics, Nordic Retail, TechNova + their vacancies)
2. **Create** – Seeds the entire dataset
3. **Read** – Retrieves companies with active vacancies using the recommended two-query pattern
4. **Update** – Modifies a vacancy (title + status)
5. **Create (extra)** – Adds a brand new company with a vacancy
6. **Delete** – Removes a specific vacancy
7. Final verification using the reliable read pattern

## How to run

```bash
cd Examples/SharpCoreDB.EFCoreCrudDemo
dotnet run
```

## Key Takeaway

This demo shows two supported ways to read Guid-based relationships in SharpCoreDB.EntityFrameworkCore:

- The explicit two-query helper (`GetActiveWithVacanciesAsync`) used by this sample for readable, predictable SQL.
- Native EF Core `Include` with filtered navigation `Any()` and `AsSplitQuery()`, both supported for Guid keys and
  covered by `GuidKeys_IdealIncludeAndAnyPattern_NowWorks` / `GuidKeys_IdealIncludeAndAnyPattern_AsSplitQuery_NowWorks`.
