# Implementation Plan: P1 correctness follow-ups #1165–#1166

**Spec**: `specs/021-issue-limit0-ddl-whitespace/spec.md`

## Technical Approach

### #1165 `LIMIT 0` on aggregate and simple SELECT fast paths
- `SqlParser.ExecuteCountStar` now reads `LIMIT`/`OFFSET` through `ParseLimitClause` and returns no rows when the
  limit is 0 or the offset skips the one aggregate row. The general aggregate path already applied both clauses.
- `SqlParser.TryExecuteSimpleSelect` applies `Take(limit)` when `limit >= 0` (covered point lookup, indexed point
  lookup and WHERE-string fallback), so a zero limit no longer falls through as "no limit".
- `CompiledQueryExecutor.ExecuteParameterized` and `ProjectionExecutor.LimitOffset` use the same `limit >= 0` rule.
- `CompiledQueryExecutor.Execute` / `ExecuteWithDictionaries` already computed `Math.Min(..., limit)`, which yields
  zero rows for `limit = 0`.

### #1166 DDL keyword whitespace routing
- `SqlIdentifierScanner.StartsWithKeywords` matches a space-separated keyword sequence across any whitespace
  (space, tab, CR, LF and Unicode whitespace), case-insensitively and on word boundaries; it reuses a span overload
  of `TrySkipKeyword` and allocates nothing.
- Single-file `ExecuteSQLCore` routing and `ExecuteCatalogDdl` use it for `CREATE TABLE`, `DROP TABLE`,
  `CREATE [UNIQUE] [NON]CLUSTERED INDEX`, `DROP INDEX`, `CREATE JSON INDEX`, `ALTER TABLE`, `ALTER INDEX`, view,
  procedure, trigger, vector index, sequence and schema statements.
- `ExecuteCreateTableInternal` captures `IF NOT EXISTS` from the parsed regex instead of a literal substring, so
  `CREATE  TABLE  IF  NOT  EXISTS` on an existing table is a no-op.
- `Database.IsSchemaChangingStart` and `SqlQueryValidator.IsSafeStatement` share the whitespace-tolerant keyword
  matching, keeping schema persistence and validation consistent.
- `BinaryProtocolHandler.StartsWithKeywordPair` applies the same keyword-pair rule to PostgreSQL wire command tags,
  pinned by `BinaryProtocolCommandTagTests.HandleQueryAsync_DdlWithWhitespaceBetweenKeywords_ShouldReportTheDdlTag`.

## Files
- `src/SharpCoreDB/Services/SqlIdentifierScanner.cs`
- `src/SharpCoreDB/DatabaseExtensions.cs`
- `src/SharpCoreDB/Services/SqlParser.DML.cs`, `SqlParser.Core.cs`
- `src/SharpCoreDB/Services/CompiledQueryExecutor.cs`, `SqlQueryValidator.cs`
- `src/SharpCoreDB/Optimizations/ProjectionExecutor.cs`
- `src/SharpCoreDB/Database/Core/Database.Core.cs`
- `src/SharpCoreDB.Server.Core/BinaryProtocolHandler.cs`
- `tests/SharpCoreDB.Tests/Storage/LimitZeroIssue1165Tests.cs`,
  `tests/SharpCoreDB.Tests/Storage/DdlWhitespaceIssue1166Tests.cs`,
  `tests/SharpCoreDB.Tests/Services/CompiledQueryExecutorTests.cs`
