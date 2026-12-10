# Database Migration Guide - SharpCoreDB

> **Two operations are supported, and both need the master password.**
>
> 1. **Converting a database between the two storage layouts** — `ScdbMigrator(source, target, sourcePassword,
>    targetPassword)`, or the `DatabaseMigrator` façade when both sides use the same password.
> 2. **Changing the master password of an existing database** — `DatabaseFactory.ChangePassword(dbPath,
>    currentPassword, newPassword)`.
>
> Both are **logical** copies in the sense that matters: the tables, rows and catalogue go through the engine's own write
> path (schema as DDL, rows as SQL), so constraints, defaults and codecs behave exactly as they would in a freshly
> created database. Neither moves ciphertext between formats — that was the old block copy, which streamed the source's
> `*.dat` files into the target and reported `Success = true` while producing a `.scdb` that opened with **no tables at
> all**. Directory storage keeps its schema in `meta.dat` and derives each record's key from the password; a `.scdb` file
> keeps its schema in `sys:tabledir` with its own wrapped data key. The bytes have nothing in common, and a migration
> that says otherwise is lying.
>
> `StorageFormatSwitcher.SwitchToScdbAsync`/`SwitchToDirectoryAsync` also convert, when given **both master passwords**
> (`sourcePassword`, `targetPassword`): they run the same logical copy and then point `CurrentProvider` at the new layout.
> The password-less overloads still return a refusal — the switcher wraps an already-open provider and cannot open a second
> database without the passwords. Use `ScdbMigrator` for a one-off conversion.

## Overview

SharpCoreDB has two storage layouts, both fully supported for **use**:

|  | Directory (multi-file) | Single-file (`.scdb`) |
|---|---|---|
| Schema | `meta.dat`, encrypted with a key derived from the password | `sys:tabledir` blocks, encrypted with a wrapped DEK |
| Data | one `*.dat` file per table | pages inside the one file |
| Encryption | always on; key derived from the master password | on or off at creation (`DatabaseOptions.EnableEncryption`); when on, a random DEK is wrapped by a password-derived key |
| Password change | full rewrite (there is no DEK to re-wrap) | O(1) — re-wrap the same DEK |
| Good for | very large databases, parallel I/O, existing tooling | fast startup, single-file backups, page-aligned I/O |

Migration is optional: pick one at open time (`DatabaseOptions.StorageMode`, or a `.scdb` path).

## When to migrate

**To single-file (`.scdb`)** if you want faster startup (one file instead of hundreds), one-file backups, page-aligned
I/O on SSD, fewer file handles, incremental `VACUUM`.

**Stay with directory storage** if you have a very large database (>10 GB), need parallel I/O across files, or have
tooling that works with the multi-file layout.

**Do not migrate just to change a password** — `ChangePassword` does that in place, and for a `.scdb` file it costs one
header write.

## Migrating: directory → `.scdb`

```csharp
using SharpCoreDB.Storage.Scdb;

// Both passwords are explicit: the source is read with its own, the target is created with the second one.
using var migrator = new ScdbMigrator(
    sourcePath: "mydb/",
    targetPath: "mydb.scdb",      // must not exist yet
    sourcePassword: "old-secret",
    targetPassword: "new-secret");

var result = await migrator.MigrateAsync();

if (!result.Success)
{
    Console.WriteLine($"Migration refused or failed: {result.ErrorMessage}");
    // The source is untouched and no target was left behind.
}
else
{
    Console.WriteLine($"{result.TablesCopied} table(s), {result.RowsCopied} row(s) in {result.Duration.TotalSeconds:F1}s");
}
```

## Migrating: `.scdb` → directory

Same call, other paths — the migrator decides the direction from the paths themselves:

```csharp
using var migrator = new ScdbMigrator("mydb.scdb", "mydb-restored/", "scdb-secret", "dir-secret");
var result = await migrator.MigrateAsync();
```

A directory target is always encrypted, with `targetPassword` as the key.

## The `DatabaseMigrator` façade

If you already use `DatabaseMigrator` (or `db.MigrateToSingleFileAsync` / `db.ValidateAgainstAsync`), it is now a thin
wrapper over the logical copy. It takes **one** password, used for both sides:

```csharp
using var db = factory.Create("mydb/", "master-secret");

var result = await db.MigrateToSingleFileAsync("mydb.scdb", "master-secret");

var validation = await db.ValidateAgainstAsync("mydb.scdb", "master-secret");
if (!validation.IsValid)
{
    foreach (var difference in validation.Differences)
    {
        Console.WriteLine(difference);   // "Table 'notes' holds 2 row(s) in mydb/ and 0 in mydb.scdb."
    }
}
```

`ValidateMigrationAsync` compares the two **logically** — same tables, same row count per table, same views — because a
block-by-block comparison cannot correspond between the layouts (the old one reported "valid" for a target with no
tables at all).

## Changing the master password

```csharp
var factory = serviceProvider.GetRequiredService<DatabaseFactory>();

var change = factory.ChangePassword(
    dbPath: "mydb/",                     // or "mydb.scdb"
    currentPassword: "old-secret",
    newPassword: "new-secret");

if (!change.Success)
{
    Console.WriteLine(change.ErrorMessage);
}
```

What it costs depends on the layout, and the difference is not small:

- **`.scdb`** — the file stores a random data-encryption-key in its header, wrapped by a key derived from the password
  (`KdfSalt` + `WrappedDek` + `KdfIterations`, with an `EncryptionKeyId` rotation counter). Changing the password
  re-wraps **that same DEK** under a fresh salt and bumps the counter: one header write, **no data rewritten**. Works only
  on an encrypted file — an unencrypted `.scdb` has no key material to re-wrap, and the call says so instead of
  pretending.
- **directory** — no DEK: every record is encrypted with a key derived from the password, and so is `meta.dat`. The new
  password therefore means rewriting the database, which is done as a logical copy into a sibling directory, followed by
  an atomic swap. Rows, CHECK constraints, indexes, views, procedures and `users.json` all travel.

If the current password is wrong, the call returns `Success = false` with the reason and the database is left exactly as
it was — the original directory is restored and the temporary one deleted. A request whose new password equals the old
one is refused too.

## What travels, and what does not

| Object | Migrated | Notes |
|---|---|---|
| Tables, columns, keys, defaults | ✅ | schema replayed as DDL, so the target has the same shape |
| Rows | ✅ | copied with SQL, so codecs and conversions apply as usual |
| CHECK constraints (column and table) | ✅ | still enforced in both layouts |
| Indexes (declared definitions) | ✅ | a **UNIQUE** index is enforced by both layouts — single-file through the table's unique-key sets |
| Vector index definitions | ✅ | definitions only; the index data is rebuilt on demand, as on any reopen |
| Views, stored procedures | ✅ | catalogue replayed |
| User store (`users.json` / `sys:users`) | ✅ both directions | the same document travels; every user keeps the password they had |
| Auto-increment sequences | ✅ | the high-water mark travels, so a key the source retired is not handed out again |

## Limitations

- **WAL frames are not carried, and should not be.** A logical copy replays committed rows through the engine, so the target
  writes its own write-ahead log; there is nothing in the source's log to transfer. What the copy *does* carry is the data,
  each table's key sequence and the user store (above).

## Moving or copying a database

Both layouts can be moved with the filesystem — `Directory.Move`, Explorer, `xcopy`, a restore onto another machine —
with no handle open. A directory database's table data files belong to the directory that is opened, not to the path
recorded when the table was created (2.3.9 resolves that at open time; before it, a *copy* resolved to the **original's**
data file and wrote into the database it had been copied from). Copy the whole folder, `.salt` and `meta.dat` included,
and `.scdb` is of course a single file.

Do not copy a database while a handle has unflushed writes: close it first.

## Troubleshooting

| Symptom | Cause and fix |
|---|---|
| `The current password and the new password are the same.` | Nothing to do; the call refuses a no-op. |
| `... could not be opened with the current password: ...` | Wrong password, corrupted file, or an **unencrypted** `.scdb` (there is nothing to re-key — recreate it with `DatabaseOptions.CreateSingleFileDefault(enableEncryption: true)` and an `EncryptionPassword`). |
| `A migration needs the master passwords of the source and the target.` | You used the password-less `ScdbMigrator` constructor. Use `new ScdbMigrator(source, target, sourcePassword, targetPassword)`. |
| `The target '...' already exists.` | A logical copy fills a **fresh** database; an existing one is never overwritten. Delete or rename it first. |
| `Migration failed: Copying index '...' failed: UNIQUE constraint failed: ...` | The source data violated the unique index it declared (impossible for a faithful copy of a database that enforced it) — the source is worth a look, nothing was written to the target. |
| Tables listed, zero rows | A table's data file was deleted from the database directory, or the folder was copied without its `*.dat` files — each table reads `<db>/<table>.dat`. |

## See also

- [SCDB file format](../scdb/README.md)
- [Database manual](../manual/database.md)
- [Storage: single-file SQL limitations](../storage/SINGLE_FILE_SQL_LIMITATIONS.md)

---

**License:** MIT
**Status:** ✅ Supported (`ScdbMigrator`, `ChangePassword`) — block-level conversion is refused by design

