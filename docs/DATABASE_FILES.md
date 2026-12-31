# Database files, recognition, locking and read-only guarantees

Everything a tool needs to know about a SharpCoreDB database *before* it opens one (issue #676 items 4 and 5), and the
guarantees it can rely on once it has.

## The two layouts

| Layout | Path | Contents |
|---|---|---|
| **Single file** | `app.scdb` (any extension works) | one 512-byte header followed by pages, the block registry, the free-space map and the WAL |
| **Directory** | `app/` | `meta.dat` (the catalogue), `wal.log`, one `.dat` per table, and `.salt` |

A directory that holds no `meta.dat` is a database that has not been created yet: SharpCoreDB writes the metadata with the
first save, so opening such a directory read-write creates the database there. `DatabaseProbe.Identify` reports that case
as `IsDatabase: false` with `MayCreate: true`, and a *file* whose first eight bytes are not the magic number is refused
outright.

## The single-file header (512 bytes, little-endian)

| Offset | Size | Field | Meaning |
|---|---|---|---|
| `0x0000` | 8 | `Magic` | `0x0000_0010_4244_4353` — the bytes `SCDB\x10\x00\x00\x00` |
| `0x0008` | 2 | `FormatVersion` | `1` = legacy fixed regions, `2` = dynamic metadata layout (current) |
| `0x000A` | 2 | `PageSize` | `4096` by default |
| `0x000C` | 4 | `HeaderSize` | always `512` |
| `0x0010` | 1 | `EncryptionMode` | `0` none, `1` block data only (legacy), `2` full at-rest |
| `0x0011` | 1 | `CompressionMode` | unused, always `0` |
| `0x0012` | 2 | `EncryptionKeyId` | rotation counter |
| `0x0014` | 12 | `Nonce` | AES-GCM nonce when encrypted |

**The header is never encrypted.** A tool can therefore tell a protected database from an unprotected one without the
password, which is what makes the folder listing in issue #676 item 4 possible.

## Recognising one without opening it

```csharp
using SharpCoreDB.Storage;

var identity = DatabaseProbe.Identify(path);
// identity.IsDatabase            true for either layout
// identity.Layout                SingleFile | Directory | None
// identity.IsEncrypted           readable from the header (single file) or from the metadata form (directory)
// identity.FormatVersion         2 for a current single-file database; null for a directory
// identity.IsFormatVersionSupported
// identity.Detail                a sentence to show as-is when IsDatabase is false
```

The probe is read-only: it opens with `FileAccess.Read` and `FileShare.ReadWrite`, creates no file, takes no lock and
works on a read-only volume. On a path that does not exist `IsDatabase` is `false` with `Detail` saying so — a tool may
then offer to create one.

Opening a path that exists but is not a database fails with `SharpCoreDBException` and
`Code == SharpCoreDBErrorCode.NotADatabase`; before issue #676 it opened without an error.

## One writer per database

SharpCoreDB gives **one process at a time** exclusive write access to a database:

- Both layouts are guarded by a lock file **beside** the database, held open with `FileShare.None` for the lifetime of
  the instance and released by the operating system when the process dies — a lock file left behind blocks nobody. The
  lock file names the holding pid and path. For a single-file database it is `<file>.lock` (`app.scdb.lock`); for a
  directory database it is `<dir>.lock` (`app.lock` for `app/`). The directory lock sits beside the directory rather
  than inside it, so `Directory.Delete(path, true)` on a database a caller has open still works and a backup that copies
  the directory does not copy the lock.
- A second process that tries to open it gets `DatabaseInUseException`, which the provider reports as
  `SharpCoreDBErrorCode.DatabaseInUse`. Inside one process, a second **read-write** handle for the same database is
  rejected with `DatabaseInUseException` as well: for a directory database unless `ConcurrencyMode.MultiWriter` is
  enabled, and always for a single-file database. Connections with the same key share the pooled instance; different
  passwords or competing handles are refused rather than given a second writer over the same data.
- Several readers may live beside a writer (see below), and readers are never pooled, so each `Open` shows the data as it
  is at that moment.
- Opening a truncated `.scdb` whose header regions or registered blocks reach past the end of the file fails with
  `ScdbCorruptionException` (`CorruptionSeverity.Critical`) instead of reopening as a valid empty schema (issue #1198).

## Read-only guarantees

`DatabaseFactory.Create(path, password, isReadOnly: true)` — and `ReadOnly=true` in a connection string — guarantees:

1. **No write reaches the storage.** A single-file database is opened with `FileAccess.Read`, so no code path can modify
   it; the directory layout is opened without creating anything either.
2. **Nothing is created.** Neither the directory, nor `.salt`, nor a lock file, nor a WAL file appears. A read-only open
   of a path that does not exist fails instead of creating it.
3. **Writes are refused, and said so.** `INSERT`, `UPDATE`, `DELETE`, DDL and index maintenance throw
   `ReadOnlyDatabaseException` in the engine and `SharpCoreDBException` with
   `Code == SharpCoreDBErrorCode.ReadOnlyViolation` through the provider. The message names the refused operation.
4. **A format that would need migration is refused**, not migrated: opening a legacy format-`1` single file read-only
   throws rather than writing a migrated copy. Through the provider this is
   `SharpCoreDBErrorCode.UnsupportedFormatVersion`.
5. **Reads are honest about freshness.** A read-only *connection* is not pooled: it builds a fresh instance per `Open` and
   disposes it on `Close`, so `open → read → close` always sees what another instance has written since. A single
   long-lived read-only *instance* is a snapshot of its open, which is what makes an indexed read repeatable.

A read-only connection therefore needs no lock and can run beside a writer in the same process or in another one.

## Error codes

`SharpCoreDBException.Code` (issue #676 item 3) — a tool branches on this instead of on the message text:

| Code | When |
|---|---|
| `PasswordRequired` | the database is encrypted and the connection string has no password |
| `PasswordIncorrect` | a password was supplied and it does not open the database |
| `DatabaseInUse` | another process, or another connection in this process, holds the database |
| `UnsupportedFormatVersion` | the format version needs a migration this open cannot perform |
| `NotADatabase` | the path exists but is not a SharpCoreDB database |
| `ReadOnlyViolation` | a write was refused because the connection is read-only |
| `Unknown` | the message explains it |
