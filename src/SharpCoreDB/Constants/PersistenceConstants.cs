// <copyright file="PersistenceConstants.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Constants;

/// <summary>
/// Constants for database persistence.
/// Modern C# 15 with binary serialization support.
/// </summary>
public static class PersistenceConstants
{
    /// <summary>The name of the metadata file (binary format).</summary>
    public const string MetaFileName = "meta.dat";  // ✅ Changed from .json to .dat

    /// <summary>
    /// The batch transaction's undo journal (issue #928): the rows an open batch transaction inserted, which reach
    /// the record file before the transaction commits. Present only while a transaction is open or died with the
    /// process; an open finds it and tombstones the rows.
    /// </summary>
    public const string BatchUndoFileName = "batch.undo";

    /// <summary>
    /// The batch transaction's commit log (issue #930): the directory layout's single commit point. The transaction's
    /// whole write set (appends, in-place overwrites, tombstone markers) is written here and flushed, and then the end
    /// marker is written — that marker is what makes the transaction committed. An open replays a log that carries it
    /// (the commit finished or was interrupted half way) and deletes a log that does not (the flush never started).
    /// </summary>
    public const string BatchCommitFileName = "batch.commit";

    /// <summary>
    /// The durable undo image of DDL executed inside a directory-layout transaction (issue #1097): the pre-DDL bytes
    /// of every file a schema change rewrites, renames or deletes, and the names of files a CREATE added. Present only
    /// while a transaction with DDL is open or died with the process; an open that finds no committed transaction
    /// restores the files from it before the row undo journal runs, and a committed transaction discards it.
    /// </summary>
    public const string DdlUndoFileName = "ddl.undo";

    /// <summary>The name of the write-ahead log file.</summary>
    public const string WalFileName = "wal.log";

    /// <summary>The file extension for table data files (binary format).</summary>
    public const string TableFileExtension = ".dat";

    // ── Table data file format versioning (Known Issue 1) ───────────────────────
    // Legacy (and NoEncryptMode=true) table files are plaintext length-prefixed
    // records: [len:4][data]... with NO magic header — byte-for-byte identical to
    // every existing SharpCoreDB version, so backward compat is guaranteed.
    //
    // When encryption is enabled (DatabaseConfig.Default, NoEncryptMode=false),
    // NEW table files carry this 8-byte magic header, followed by per-record
    // AES-256-GCM ciphertext: [len_cipher:4][nonce(12)][cipher][tag(16)]...
    // The len field stores the ciphertext size so legacy-style parsers can skip
    // records; readers detect the header and decrypt each record.
    //
    // The magic never collides with a valid legacy record because records start
    // with a 4-byte signed length; the first 4 bytes here are 0x53 0x43 0x44 0x42
    // ("SCDB" as ASCII) which as a little-endian Int32 is +1128354611 (>1GB) and
    // therefore treated as invalid-length by all existing parsers — they already
    // break on such records, so no silent misread can occur on legacy tools.
    /// <summary>The 8-byte magic header marking an encrypted per-record table data file.</summary>
    public static readonly byte[] EncryptedTableMagic = [0x53, 0x43, 0x44, 0x42, 0x01, 0x01, 0x00, 0x00];

    /// <summary>Length of <see cref="EncryptedTableMagic"/>.</summary>
    public const int EncryptedTableMagicLength = 8;

    /// <summary>The key for tables in metadata.</summary>
    public const string TablesKey = "tables";

    /// <summary>
    /// The metadata key marking whether a database stores ULIDs in the ULID-spec-compliant encoding.
    /// Absent in databases created before 1.9.5; those may contain legacy-encoded ULIDs and should be
    /// migrated with <c>Database.MigrateLegacyUlids()</c>.
    /// </summary>
    public const string UlidSpecMarkerKey = "ulidSpec";

    /// <summary>
    /// The metadata key holding the database's catalog objects — views, stored procedures and (single-file only) the
    /// table-level CHECK expressions — as <see cref="DatabaseCatalogDto"/>. Absent in databases written before 2.3.8.
    /// </summary>
    public const string CatalogKey = "catalog";

    /// <summary>
    /// The name of the auto-generated internal row identifier column.
    /// Injected as primary key when a table is created without an explicit PRIMARY KEY.
    /// Uses ULID type for globally unique, lexicographically sortable identifiers.
    /// Hidden from SELECT * but queryable via explicit column reference.
    /// </summary>
    public const string InternalRowIdColumnName = "_rowid";

    /// <summary>
    /// Hidden per-row column of <c>DataType.Long</c> that materialises the persisted virtual SQLite
    /// <c>rowid</c> when <see cref="SqliteRowIdMode.VirtualInteger"/> is enabled for a keyless table.
    /// It is storage, not schema: hidden from <c>SELECT *</c>, metadata and <c>PRAGMA table_info</c>.
    /// </summary>
    public const string VirtualRowIdColumnName = "__scdb_vrowid";

    /// <summary>Whether <paramref name="name"/> is the hidden virtual rowid column.</summary>
    /// <param name="name">A column name.</param>
    /// <returns><see langword="true"/> for the internal virtual rowid column.</returns>
    public static bool IsVirtualRowIdColumnName(string? name) =>
        string.Equals(name, VirtualRowIdColumnName, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="name"/> is the hidden auto ULID row identity column.</summary>
    /// <param name="name">A column name.</param>
    /// <returns><see langword="true"/> for the internal ULID rowid column.</returns>
    public static bool IsInternalRowIdColumnName(string? name) =>
        string.Equals(name, InternalRowIdColumnName, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="name"/> is one of the hidden internal storage columns.</summary>
    /// <param name="name">A column name.</param>
    /// <returns><see langword="true"/> for <c>_rowid</c> or <c>__scdb_vrowid</c>.</returns>
    public static bool IsHiddenInternalColumnName(string? name) =>
        IsInternalRowIdColumnName(name) || IsVirtualRowIdColumnName(name);
}
