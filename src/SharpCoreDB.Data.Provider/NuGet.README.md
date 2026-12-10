# SharpCoreDB.Data.Provider 2.3.10

> Current package version **2.3.10**; the release notes below describe the version they name.
**ADO.NET Data Provider for SharpCoreDB**

Complete ADO.NET provider enabling standard database connectivity patterns with SharpCoreDB's encryption and performance.

## What's new in 2.3.x

- **Real key metadata (2.3.0)** — `GetSchema`/`GetColumns` report `IsPrimaryKey`, `IsUnique`, `IsAutoIncrement`,
  `DefaultValue`/`DefaultExpression`, composite `PrimaryKeyColumns`, unique constraints and the `_rowid` locator,
  so a tool can edit rows without guessing from values.
- **`PRAGMA table_info(name)`** answers on directory *and* single-file storage with SQLite's row shape.
- **Transactions that survive the commit (2.3.1)** — a committed transaction no longer empties the primary-key
  index (reads through the same connection kept working only because tests reopened first), and a rolled-back insert
  no longer reappears after a reopen.
- **`ALTER TABLE … ADD/DROP/RENAME COLUMN`** keeps existing rows readable and persists on both layouts.
- **Reading back what you wrote** — a default read from the metadata JSON is converted to the column's type, and a
  folded constant `DEFAULT (2 * 3)` no longer throws on insert.

## Features

- **ADO.NET Compatibility**: DbConnection, DbCommand, DbDataReader implementations
- **Standard Patterns**: Connection pooling, parameterized queries, transactions
- **Schemas and metadata**: column identity, keys, constraints, indexes and `PRAGMA table_info`
- **Encryption**: AES-256-GCM transparent encryption
- **Production Ready**: tested against the studio that consumes it (SCDMS), see `docs/SCDMS.md`

## 💻 Quick Example

```csharp
using System.Data;
using SharpCoreDB.Data.Provider;

using var connection = new SharpCoreDbConnection("mydb.scdb", "password");
connection.Open();

using var command = connection.CreateCommand();
command.CommandText = "SELECT * FROM users WHERE id = @id";
command.Parameters.Add("@id", 1);

using var reader = command.ExecuteReader();
while (reader.Read())
{
    Console.WriteLine($"Name: {reader["name"]}");
}
```

## 📚 Documentation

- [Full Documentation](https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/INDEX.md)
- [Changelog](https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/CHANGELOG.md)

## 📦 Installation

```bash
dotnet add package SharpCoreDB.Data.Provider --version 2.2.0
```

**Requires:** SharpCoreDB v1.9.5+

---

**Version:** 1.9.5 | **Status:** ✅ Production Ready




