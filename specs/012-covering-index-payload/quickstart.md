# Quickstart — covering index payload and covered point reads (issue #932)

Build the test project and run the new class through the Microsoft.Testing.Platform executable (not `dotnet test`):

```powershell
dotnet build tests\SharpCoreDB.Tests\SharpCoreDB.Tests.csproj -c Release -f net11.0
tests\SharpCoreDB.Tests\bin\Release\net11.0\SharpCoreDB.Tests.exe -filterVSTest 'FullyQualifiedName~CoveringIndexPayloadTests'
```

Manual SQL walk-through (directory layout):

```sql
CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT, classification1 INTEGER, classification2 INTEGER);
INSERT INTO t (id, name, classification1, classification2) VALUES (7, 'seven', 10, 20);
CREATE NONCLUSTERED INDEX ix_t_id_include ON t (id) INCLUDE (classification1, classification2);

SELECT classification1 FROM t WHERE id = 7;   -- covered: answered from the index entry
SELECT name           FROM t WHERE id = 7;    -- not covered: reads the row
```

Measured acceptance (tests reach the table handle through `Database.TryGetTable`):

| Query | `CoveredIndexReads` | `IndexRowReads` |
|---|---|---|
| `SELECT classification1 FROM t WHERE id = 7` (covered) | 1 | 0 |
| `SELECT name FROM t WHERE id = 7` (not covered) | 0 | ≥ 1 |
| covered query after `UPDATE` / `DELETE` / reopen | reflects the write; payload rebuilt on open | |
