# Quickstart — index usage and redundancy (issue #933)

Build the test project and run the new class through the Microsoft.Testing.Platform executable (not `dotnet test`):

```powershell
dotnet build tests\SharpCoreDB.Tests\SharpCoreDB.Tests.csproj -c Release -f net11.0
tests\SharpCoreDB.Tests\bin\Release\net11.0\SharpCoreDB.Tests.exe -filterVSTest 'FullyQualifiedName~IndexUsageAndRedundancyTests'
```

Manual SQL walk-through (any `IDatabase`):

```sql
CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT, classification1 INTEGER, classification2 INTEGER);
INSERT INTO notes (id, body, classification1, classification2) VALUES (1, 'first', 10, 20), (2, 'second', 11, 21);
CREATE INDEX ix_notes_body ON notes (body);
CREATE INDEX ix_notes_class1 ON notes (classification1) USING BTREE;
CREATE INDEX ix_plain ON notes (id);

SELECT id FROM notes WHERE body = 'second';        -- seek on ix_notes_body
SELECT *  FROM notes WHERE classification1 >= 10;  -- scan on ix_notes_class1

SELECT index_name, is_primary, seeks, scans, rows_returned, last_used
FROM information_schema.index_usage WHERE table_name = 'notes' ORDER BY index_name;

SELECT index_name, index_columns, redundant_with, reason
FROM information_schema.index_redundancy WHERE table_name = 'notes';

PRAGMA index_usage('notes');

SELECT index_name, is_primary FROM information_schema.indexes WHERE table_name = 'notes';
```

Expected: `ix_notes_body` shows `seeks >= 1` and a timestamp, `ix_notes_class1` shows `scans >= 1`, `ix_plain` shows zeros
and `NULL`, the redundancy view names `ix_plain` as redundant with the key (`PRIMARY KEY`), and `information_schema.indexes`
reports `ix_plain` as `is_primary = NO` while the key's own row (`id`) is `YES`.
