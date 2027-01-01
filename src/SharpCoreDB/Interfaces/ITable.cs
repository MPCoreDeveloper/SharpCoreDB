// <copyright file="ITable.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Interfaces;

using SharpCoreDB.DataStructures;
using SharpCoreDB.Storage.Hybrid;

/// <summary>
/// Interface for a database table.
/// </summary>
public interface ITable
{
    /// <summary>
    /// Gets the table name.
    /// </summary>
    string Name { get; set; }

    /// <summary>
    /// Gets the column names.
    /// </summary>
    List<string> Columns { get; }

    /// <summary>
    /// Evaluates a WHERE clause against one row.
    /// </summary>
    /// <param name="row">The candidate row, keyed by column name.</param>
    /// <param name="where">The SQL WHERE predicate, or <see langword="null"/>/empty for "every row".</param>
    /// <returns><see langword="true"/> when the row satisfies the predicate.</returns>
    /// <remarks>
    /// A real table <b>raises</b> for a predicate its evaluator cannot answer (<c>MATCH (x) AGAINST (y)</c>), which is
    /// how the SQL layer refuses an unimplementable filter instead of silently matching every row or none. The class
    /// scan paths call it per row; <see cref="SqlParser"/> calls it once against an all-NULL probe row so the refusal
    /// does not depend on which scan implementation the storage mode happens to use. The default answers
    /// <see langword="true"/> so an implementation without a text evaluator (a test double) is never asked to validate
    /// anything.
    /// </remarks>
    bool MatchesPredicate(Dictionary<string, object> row, string? where) => true;

    /// <summary>
    /// Gets the column types.
    /// </summary>
    List<DataType> ColumnTypes { get; }

    /// <summary>
    /// Gets the data file path.
    /// </summary>
    string DataFile { get; set; }

    /// <summary>
    /// Gets the primary key column index.
    /// </summary>
    int PrimaryKeyIndex { get; }

    /// <summary>
    /// Gets the active SQL dialect profile for the database/session this table belongs to (spec 010). The dialect
    /// decides how an unnamed PRIMARY KEY constraint is named: the PostgreSQL and T-SQL profiles report
    /// <c>&lt;table&gt;_pkey</c>, the SQLite profiles the deterministic <c>PRIMARY_KEY:&lt;table&gt;</c> marker the
    /// engine always used. The default keeps the SQLite behaviour so a test double never has to declare a dialect.
    /// </summary>
    SqlDialectKind SqlDialect => SqlDialectKind.Native;

    /// <summary>
    /// Gets the ordinals of the columns that make up the table's declared primary key, in key order.
    /// <para>
    /// Directory storage keeps one key column, so this is <c>[PrimaryKeyIndex]</c>; a composite
    /// <c>PRIMARY KEY (a, b)</c> is enforced there as a UNIQUE constraint over its columns (SQLite's rule for a
    /// rowid table) and appears in <see cref="UniqueConstraints"/> instead. Single-file storage records every
    /// key column and overrides this member to report them all. Empty when the table has no primary key —
    /// such a table is identified by its <see cref="HasInternalRowId">internal row id</see>.
    /// </para>
    /// </summary>
    IReadOnlyList<int> PrimaryKeyOrdinals => PrimaryKeyIndex >= 0 ? [PrimaryKeyIndex] : [];

    /// <summary>
    /// Gets whether this table has an auto-generated internal <c>_rowid</c> column.
    /// When true, the table was created without an explicit PRIMARY KEY and SharpCoreDB
    /// automatically injected a ULID-based <c>_rowid</c> column as the primary key.
    /// The <c>_rowid</c> column is hidden from <c>SELECT *</c> results but can be
    /// queried explicitly via <c>SELECT _rowid, ...</c>.
    /// </summary>
    /// <remarks>
    /// This follows the SQLite rowid pattern: every table has a unique row identifier,
    /// but it is only visible when explicitly requested. Unlike SQLite's integer rowid,
    /// SharpCoreDB uses ULID which is globally unique and lexicographically sortable.
    /// </remarks>
    bool HasInternalRowId { get; }

    /// <summary>
    /// B5: gets whether this table uses the fixed-width record layout (out-of-line overflow arena).
    /// Legacy (1.x) tables store variable-length records and report <c>false</c> until migrated
    /// with <see cref="IDatabase.MigrateTableToFixedWidth"/> (or auto-migrated on reopen when the
    /// database config opts into <c>FixedWidthRecordLayout</c>).
    /// </summary>
    bool IsFixedWidthRecords => false;

    /// <summary>
    /// Gets the inline capacity of the fixed-width record layout (§4b) this table was written with. Persisted with the
    /// table's metadata so a reopened database decodes with the capacity its records were written with rather than with
    /// the opening config; 0 is the historical layout (every variable-length value goes to the overflow arena).
    /// </summary>
    int FixedWidthInlineValueBytes => 0;

    /// <summary>
    /// Gets whether columns are auto-generated.
    /// </summary>
    List<bool> IsAuto { get; }

    /// <summary>
    /// Gets whether columns are NOT NULL.
    /// </summary>
    List<bool> IsNotNull { get; }

    /// <summary>
    /// Gets the default values for columns.
    /// </summary>
    List<object?> DefaultValues { get; }

    /// <summary>
    /// Gets the foreign key constraints.
    /// </summary>
    List<ForeignKeyConstraint> ForeignKeys { get; }

    /// <summary>
    /// Gets the unique constraints (column names or composite).
    /// </summary>
    List<List<string>> UniqueConstraints { get; }

    /// <summary>
    /// Gets the per-column collation types.
    /// Follows the same per-column list pattern as <see cref="IsAuto"/>, <see cref="IsNotNull"/>, etc.
    /// Defaults to <see cref="CollationType.Binary"/> for all columns.
    /// </summary>
    List<CollationType> ColumnCollations { get; }

    /// <summary>
    /// Gets the per-column locale names for <see cref="CollationType.Locale"/> columns.
    /// Null entries indicate no locale (non-Locale collation types).
    /// ✅ Phase 9: Parallel list to <see cref="ColumnCollations"/>.
    /// </summary>
    List<string?> ColumnLocaleNames { get; }

    // ── DDL lifecycle members ───────────────────────────────────────────────
    // These have default implementations so existing test fakes that implement
    // ITable for read-only purposes do not need to be updated.

    /// <summary>
    /// Gets or sets the storage engine mode for this table.
    /// Directory-mode tables use <see cref="StorageMode.Columnar"/> or <see cref="StorageMode.PageBased"/>.
    /// Single-file tables default to <see cref="StorageMode.Columnar"/> and the value is schema-only.
    /// </summary>
    StorageMode StorageMode { get => StorageMode.Columnar; set { /* Intentionally ignored in this implementation. */ } }

    /// <summary>
    /// Gets or sets the primary key B-tree index.
    /// Directory-mode tables use a full BTree; single-file tables use a no-op implementation.
    /// </summary>
    IIndex<string, long> Index { get => NullIndex.Instance; set { /* Intentionally ignored in this implementation. */ } }

    /// <summary>
    /// Gets or sets per-column DEFAULT expressions (SQL expression strings).
    /// </summary>
    List<string?> DefaultExpressions { get => []; set { /* Intentionally ignored in this implementation. */ } }

    /// <summary>
    /// Gets the declared SQL type text of a column as the table's <c>CREATE TABLE</c> wrote it, its size argument
    /// included (<c>VECTOR(3)</c>, <c>VARCHAR(20)</c>), or <see langword="null"/> when the table keeps no declaration
    /// for that column.
    /// <para>
    /// The declaration is the only place a <c>VECTOR(n)</c> column's dimension survives when the column holds no row
    /// yet: <see cref="ColumnTypes"/> carries <see cref="DataType.Vector"/> without a dimension. Issue #1056 finding
    /// 2 — an index created on an empty <c>VECTOR(3)</c> column was built for a guessed 1536 dimensions because
    /// nothing asked the DDL what the column declared.
    /// </para>
    /// </summary>
    /// <param name="columnName">The column name.</param>
    /// <returns>The declared type text (for example <c>VECTOR(3)</c>), or <see langword="null"/>.</returns>
    string? GetDeclaredColumnType(string columnName) => null;

    /// <summary>
    /// Gets or sets the table's <c>CREATE TABLE</c> text as SQLite stores it in <c>sqlite_schema.sql</c> (see
    /// <see cref="Services.SqliteSchemaText.Normalize"/>), kept up to date by <c>ALTER TABLE</c>. <c>sqlite_master</c>
    /// reports it, and <c>PRAGMA table_info</c> reads each column's declared type, NOT NULL, default text and key position
    /// from it. Null for a table created before it was recorded, or by <c>CREATE TABLE … AS SELECT</c>.
    /// </summary>
    string? CreateSql { get => null; set => _ = value; }

    /// <summary>
    /// Gets or sets per-column CHECK constraint expressions.
    /// </summary>
    List<string?> ColumnCheckExpressions { get => []; set { /* Intentionally ignored in this implementation. */ } }

    /// <summary>
    /// Gets or sets the per-column computed-column expressions (<see langword="null"/> = plain column) of
    /// <c>GENERATED ALWAYS AS (expr) [STORED|VIRTUAL]</c>.
    /// </summary>
    List<string?> GeneratedColumnExpressions { get => []; set => _ = value; /* ignored by an implementation without them */ }

    /// <summary>
    /// Gets or sets the per-column generation kinds (issue #874): the storage keyword of a computed column and the
    /// generation of an identity column (see <c>ColumnGenerationKind</c> for the vocabulary). <see langword="null"/>
    /// entries — and a list shorter than the columns — mean "nothing recorded".
    /// </summary>
    List<string?> ColumnGenerationKinds { get => []; set => _ = value; /* ignored by an implementation without them */ }

    /// <summary>Gets the per-column identity/auto-increment seed (1 when not declared).</summary>
    List<long> AutoIncrementSeeds => [];

    /// <summary>Gets the per-column identity/auto-increment step (1 when not declared).</summary>
    List<long> AutoIncrementSteps => [];

    /// <summary>
    /// Gets or sets table-level CHECK constraint expressions.
    /// </summary>
    List<string> TableCheckConstraints { get => []; set { /* Intentionally ignored in this implementation. */ } }

    /// <summary>
    /// Gets the index definitions this table declared — <c>CREATE [UNIQUE] INDEX</c> and <c>CREATE VECTOR INDEX</c> — as
    /// the schema keeps them so they survive a reopen.
    /// <para>
    /// This is the persisted form, not the live engine state: a reopened database reads the definitions back and
    /// re-registers them, which is what restores both the catalog rows and a unique index's enforcement. The metadata
    /// contract (<c>information_schema.indexes</c>, the gRPC/REST schema routes) reads this list, so the two storage
    /// layouts cannot report different indexes for the same DDL.
    /// </para>
    /// </summary>
    IReadOnlyList<PersistedIndexDto> RegisteredIndexDefinitions { get => []; }

    /// <summary>
    /// Gets or sets the vector query optimizer this table reports row changes to (issue #963), or <see langword="null"/>
    /// when no optimizer drives this table.
    /// <para>
    /// Every write path reports the row it just made durable — the primary-key value and the value of each
    /// vector-indexed column — through <see cref="IVectorQueryOptimizer.OnRowChanged"/> and
    /// <see cref="IVectorQueryOptimizer.OnRowRemoved"/>, so a live vector index keeps answering the table as it is now
    /// instead of as it was at build time. The engine's SQL parser attaches the optimizer to every table it drives, so
    /// a table written without a SQL session (raw <see cref="ITable.Insert"/> on a handle opened without a parser) has
    /// none and its index artifact is discarded on close rather than trusted.
    /// </para>
    /// <para>
    /// A default member: an implementation that ignores it (or a decorator that wraps a table) keeps compiling, and a
    /// write to it simply notifies nobody.
    /// </para>
    /// </summary>
    IVectorQueryOptimizer? VectorQueryOptimizer { get => null; set { _ = value; /* Intentionally ignored in this implementation. */ } }

    /// <summary>
    /// Gets the in-memory usage counters of one catalogue index since the database was opened (issue #933):
    /// point lookups, range scans, the index positions they returned and the last UTC use.
    /// <para>
    /// The counters are per handle and never persisted, so an index that has not been used records
    /// <see cref="IndexUsageSnapshot.None"/>. Implementations without a secondary-index access path (single-file
    /// storage, MVCC tables) answer the zero snapshot.
    /// </para>
    /// </summary>
    /// <param name="indexName">The catalogue index name.</param>
    /// <returns>The counters, or <see cref="IndexUsageSnapshot.None"/> when the index was not used.</returns>
    IndexUsageSnapshot GetIndexUsage(string indexName) => IndexUsageSnapshot.None;

    /// <summary>
    /// Records an index definition and registers it with the storage engine. Called by the DDL that declares an index
    /// and by the load path that restores one, so there is exactly one registration path.
    /// </summary>
    /// <param name="definition">The definition to record.</param>
    void RegisterIndexDefinition(PersistedIndexDto definition) { }

    /// <summary>
    /// Removes an index definition — and its engine registration — by name.
    /// </summary>
    /// <param name="indexName">The declared index name.</param>
    /// <returns><see langword="true"/> when one was removed.</returns>
    bool RemoveIndexDefinition(string indexName) => false;

    /// <summary>
    /// Checks that a <c>UNIQUE</c> index can be created over the rows the table holds now, without registering
    /// anything. The default scans <see cref="Select(string?, string?, bool, bool)"/> and applies the shared
    /// <see cref="Services.UniqueKeyRules.VerifyRowsUnique"/> check so any <see cref="ITable"/> implementation gets
    /// the same SQLite-compatible validation; both concrete layouts override it with their storage-aware path.
    /// </summary>
    /// <param name="columns">The index's columns, in declaration order.</param>
    /// <param name="filter">The filtered index predicate, or <see langword="null"/> for an index over every row.</param>
    void VerifyUniqueIndexCanBeCreated(IReadOnlyList<string> columns, string? filter = null)
    {
        ArgumentNullException.ThrowIfNull(columns);
        var keyColumns = new List<string>(columns.Count);
        foreach (var column in columns)
        {
            var declared = Columns.Find(candidate => candidate.Equals(column, StringComparison.OrdinalIgnoreCase));
            if (declared is null)
            {
                throw new InvalidOperationException($"no such column: {column}");
            }

            keyColumns.Add(declared);
        }

        var collations = new CollationType[keyColumns.Count];
        for (int i = 0; i < keyColumns.Count; i++)
        {
            int ordinal = Columns.IndexOf(keyColumns[i]);
            collations[i] = ordinal >= 0 && ordinal < ColumnCollations.Count
                ? ColumnCollations[ordinal]
                : CollationType.Binary;
        }

        Services.UniqueKeyRules.VerifyRowsUnique(
            Select(null, null, true, false),
            keyColumns,
            collations,
            filter is null ? null : row => MatchesPredicate(row, filter),
            (duplicateColumns, _) => throw new InvalidOperationException(
                $"UNIQUE constraint failed: {string.Join(", ", duplicateColumns.Select(column => $"{Name}.{column}"))}"));
    }

    /// <summary>
    /// Tells the table that its <c>UNIQUE</c> constraint definitions changed (added or dropped), so a layout with
    /// derived uniqueness state can refresh or drop it. The default is a no-op; both concrete layouts override it.
    /// </summary>
    /// <param name="dropped"><see langword="true"/> when a constraint was dropped, <see langword="false"/> when added.</param>
    void RefreshUniqueConstraintIndexes(bool dropped) { }

    /// <summary>
    /// Initializes (or re-initializes) the underlying storage engine for this table.
    /// For directory-mode tables this opens or creates the columnar/page-based file.
    /// For single-file tables this is a no-op (storage is managed by the provider).
    /// </summary>
    void InitializeStorageEngine() { }

    /// <summary>
    /// Returns true if an index (by name or column name) exists on this table.
    /// Used by <c>CREATE INDEX IF NOT EXISTS</c> to avoid duplicate creation.
    /// Single-file tables without a real index registry always return false.
    /// </summary>
    /// <param name="nameOrColumn">Index name or column name to check.</param>
    /// <returns>True if the index exists.</returns>
    bool HasIndex(string nameOrColumn) => false;

    /// <summary>
    /// Applies the given <paramref name="schema"/> definition to this table instance.
    /// Called by <c>SqlParser.ExecuteCreateTable</c> after the factory creates the table
    /// object but before it is registered or its storage is initialised.
    /// The default implementation is a no-op; concrete classes override this to populate
    /// their internal schema fields without requiring individual property setters on the interface.
    /// </summary>
    /// <param name="schema">The full schema definition produced by DDL parsing.</param>
    void ApplySchema(TableSchemaDefinition schema) { }

    // ── Insert ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Inserts a row into the table.
    /// </summary>
    /// <param name="row">The row data.</param>
    void Insert(Dictionary<string, object> row);

    /// <summary>
    /// Inserts multiple rows into the table in a single batch operation.
    /// CRITICAL PERFORMANCE: Uses AppendBytesMultiple for 5-10x faster bulk inserts.
    /// </summary>
    /// <param name="rows">The list of rows to insert.</param>
    /// <returns>Array of file positions where each row was written.</returns>
    long[] InsertBatch(List<Dictionary<string, object>> rows);

    /// <summary>
    /// ✅ NEW: Inserts multiple rows from binary-encoded buffer (zero-allocation path).
    /// Uses StreamingRowEncoder format to avoid Dictionary materialization.
    /// Expected: 40-60% faster than InsertBatch() for large batches (10K+ rows).
    /// </summary>
    /// <param name="encodedData">Binary-encoded row data from StreamingRowEncoder.</param>
    /// <param name="rowCount">Number of rows encoded in the buffer.</param>
    /// <returns>Array of file positions where each row was written.</returns>
    long[] InsertBatchFromBuffer(ReadOnlySpan<byte> encodedData, int rowCount);

    /// <summary>
    /// Selects rows from the table with optional filtering and ordering.
    /// </summary>
    /// <param name="where">The where clause string.</param>
    /// <param name="orderBy">The column to order by.</param>
    /// <param name="asc">Whether to order ascending.</param>
    /// <returns>The selected rows.</returns>
    List<Dictionary<string, object>> Select(string? where = null, string? orderBy = null, bool asc = true);

    /// <summary>
    /// Selects rows from the table with optional filtering, ordering, and encryption bypass.
    /// </summary>
    /// <param name="where">The where clause string.</param>
    /// <param name="orderBy">The column to order by.</param>
    /// <param name="asc">Whether to order ascending.</param>
    /// <param name="noEncrypt">If true, bypasses encryption for this select.</param>
    /// <returns>The selected rows.</returns>
    List<Dictionary<string, object>> Select(string? where, string? orderBy, bool asc, bool noEncrypt);

    /// <summary>
    /// Selects rows including the hidden internal storage columns (<c>_rowid</c>, and <c>__scdb_vrowid</c> in virtual
    /// integer rowid mode). The vector index reads its rows through this while it builds, so it can record each row's
    /// key and resolve a hit to its row instead of to a position in a fresh read (issue #962). A table with no hidden
    /// columns answers as <see cref="Select(string?, string?, bool, bool)"/> does.
    /// </summary>
    /// <param name="where">The where clause string.</param>
    /// <param name="orderBy">The column to order by.</param>
    /// <param name="asc">Whether to order ascending.</param>
    /// <param name="noEncrypt">If true, bypasses encryption for this select.</param>
    /// <returns>The selected rows, hidden storage columns included.</returns>
    List<Dictionary<string, object>> SelectIncludingRowId(string? where, string? orderBy, bool asc, bool noEncrypt) =>
        Select(where, orderBy, asc, noEncrypt);

    /// <summary>
    /// Updates rows in the table.
    /// </summary>
    /// <param name="where">The where clause string.</param>
    /// <param name="updates">The updates to apply.</param>
    void Update(string? where, Dictionary<string, object> updates);

    /// <summary>
    /// Updates rows matching <paramref name="where"/> and returns the number of affected rows.
    /// The default implementation preserves the historic two-pass behavior (Select for the count,
    /// then Update) so third-party <see cref="ITable"/> implementations keep working without
    /// changes. Core implementations (<see cref="Table"/>, <see cref="SingleFileTable"/>) override
    /// this with a single-pass path so the SQL UPDATE path does not materialize every matching row
    /// just to count it.
    /// </summary>
    /// <param name="where">The where clause string.</param>
    /// <param name="updates">The updates to apply.</param>
    /// <returns>The number of affected rows.</returns>
    int UpdateAffectedCount(string? where, Dictionary<string, object> updates)
    {
        var count = Select(where, null, true, false).Count;
        Update(where, updates);
        return count;
    }

    /// <summary>
    /// Updates the rows for which <paramref name="rowPredicate"/> is true and returns the number of affected rows.
    /// The predicate form exists for a parameterised UPDATE (issue #674, step 2): the AST evaluator resolves the
    /// parameters by name, so no value has to be rendered into a WHERE clause. <see cref="DataStructures.Table"/> and
    /// <see cref="SingleFileTable"/> run the same path as the WHERE-text overload (in-place update, constraints); the
    /// default implementation is a scan plus <see cref="UpdateByPrimaryKey"/>, so a third-party implementation keeps
    /// working.
    /// </summary>
    /// <param name="rowPredicate">The predicate a row must satisfy.</param>
    /// <param name="updates">The column updates to apply.</param>
    /// <returns>The number of affected rows.</returns>
    int UpdateAffectedCount(Func<Dictionary<string, object>, bool> rowPredicate, Dictionary<string, object> updates)
    {
        ArgumentNullException.ThrowIfNull(rowPredicate);
        ArgumentNullException.ThrowIfNull(updates);
        if (PrimaryKeyIndex < 0)
        {
            throw new NotSupportedException(
                $"{GetType().Name} does not support an UPDATE through a row predicate without a primary key.");
        }

        var keyColumn = Columns[PrimaryKeyIndex];
        var affected = 0;
        foreach (var row in Select(null, null, true, false))
        {
            if (rowPredicate(row) &&
                row.TryGetValue(keyColumn, out var key) &&
                key is not null and not DBNull &&
                UpdateByPrimaryKey(key, updates))
            {
                affected++;
            }
        }

        return affected;
    }

    /// <summary>
    /// Updates rows matching <paramref name="where"/> with SET values that are computed per row
    /// (<c>SET n = n + 1</c>) and returns the number of affected rows. Every function reads the row as it was before
    /// the statement, and every value is computed before the first row is written. The default implementation throws
    /// <see cref="NotSupportedException"/>; <see cref="Table"/> and <see cref="SingleFileTable"/> implement it.
    /// </summary>
    /// <param name="where">The where clause string.</param>
    /// <param name="updates">The SET values that are the same for every row.</param>
    /// <param name="computed">The SET columns whose value is computed from the row, with the function computing it.</param>
    /// <returns>The number of affected rows.</returns>
    int UpdateAffectedCount(
        string? where,
        Dictionary<string, object> updates,
        IReadOnlyList<KeyValuePair<string, Func<Dictionary<string, object>, object?>>> computed) =>
        computed.Count == 0
            ? UpdateAffectedCount(where, updates)
            : throw new NotSupportedException($"{GetType().Name} does not support an UPDATE whose SET value is an expression.");

    /// <summary>
    /// Updates the rows for which <paramref name="rowPredicate"/> is true, with SET values computed per row, and returns
    /// the number of affected rows: the predicate form of the overload above, for an UPDATE whose WHERE or SET value holds
    /// a subquery, which the AST evaluator answers per row. The default implementation throws
    /// <see cref="NotSupportedException"/> when a value is computed; <see cref="DataStructures.Table"/> and
    /// <see cref="SingleFileTable"/> implement it.
    /// </summary>
    /// <param name="rowPredicate">The predicate a row must satisfy.</param>
    /// <param name="updates">The SET values that are the same for every row.</param>
    /// <param name="computed">The SET columns whose value is computed from the row, with the function computing it.</param>
    /// <returns>The number of affected rows.</returns>
    int UpdateAffectedCount(
        Func<Dictionary<string, object>, bool> rowPredicate,
        Dictionary<string, object> updates,
        IReadOnlyList<KeyValuePair<string, Func<Dictionary<string, object>, object?>>> computed) =>
        computed.Count == 0
            ? UpdateAffectedCount(rowPredicate, updates)
            : throw new NotSupportedException($"{GetType().Name} does not support an UPDATE whose SET value is an expression.");

    /// <summary>
    /// Deletes rows from the table.
    /// </summary>
    /// <param name="where">The where clause string.</param>
    void Delete(string? where);

    /// <summary>
    /// Deletes rows matching <paramref name="where"/> and returns the affected (pre-delete) rows.
    /// The default implementation preserves the historic two-pass behavior (Select to capture the
    /// rows, then Delete) so third-party <see cref="ITable"/> implementations keep working without
    /// changes. Core implementations (<see cref="Table"/>, <see cref="SingleFileTable"/>) override
    /// this with a single-pass path so the SQL DELETE path does not materialize the same rows twice.
    /// </summary>
    /// <param name="where">The where clause string.</param>
    /// <returns>The rows that were deleted (pre-delete values).</returns>
    List<Dictionary<string, object>> DeleteAffectedRows(string? where)
    {
        var rows = Select(where, null, true, false);
        Delete(where);
        return rows;
    }

    /// <summary>
    /// Deletes the rows for which <paramref name="rowPredicate"/> is true and returns them (pre-delete values): the
    /// predicate form, for a DELETE whose WHERE holds a subquery, which the AST evaluator answers per row. The default
    /// implementation throws <see cref="NotSupportedException"/>; <see cref="DataStructures.Table"/> and
    /// <see cref="SingleFileTable"/> implement it.
    /// </summary>
    /// <param name="rowPredicate">The predicate a row must satisfy.</param>
    /// <returns>The rows that were deleted (pre-delete values).</returns>
    List<Dictionary<string, object>> DeleteAffectedRows(Func<Dictionary<string, object>, bool> rowPredicate) =>
        throw new NotSupportedException($"{GetType().Name} does not support a DELETE through a row predicate.");

    /// <summary>
    /// Updates at most <paramref name="rowLimit"/> rows matching <paramref name="where"/> and returns the number of
    /// affected rows: the row-limited UPDATE that a T-SQL <c>UPDATE TOP (n)</c> is rewritten to (issue #941). A
    /// <see langword="null"/> limit is the unrestricted statement. The default implementation refuses a limit — it
    /// would otherwise update every matching row — and <see cref="DataStructures.Table"/> and
    /// <see cref="SingleFileTable"/> implement it.
    /// </summary>
    /// <param name="where">The where clause string.</param>
    /// <param name="updates">The updates to apply.</param>
    /// <param name="rowLimit">The most rows to update, or <see langword="null"/> for all of them.</param>
    /// <returns>The number of affected rows.</returns>
    int UpdateAffectedCount(string? where, Dictionary<string, object> updates, int? rowLimit) =>
        rowLimit is null
            ? UpdateAffectedCount(where, updates)
            : throw new NotSupportedException($"{GetType().Name} does not support a row-limited UPDATE (TOP n).");

    /// <summary>
    /// Updates at most <paramref name="rowLimit"/> rows for which <paramref name="rowPredicate"/> is true: the
    /// predicate form, for a row-limited UPDATE whose WHERE holds a subquery. The default implementation refuses a
    /// limit; <see cref="DataStructures.Table"/> and <see cref="SingleFileTable"/> implement it.
    /// </summary>
    /// <param name="rowPredicate">The predicate a row must satisfy.</param>
    /// <param name="updates">The column updates to apply.</param>
    /// <param name="rowLimit">The most rows to update, or <see langword="null"/> for all of them.</param>
    /// <returns>The number of affected rows.</returns>
    int UpdateAffectedCount(Func<Dictionary<string, object>, bool> rowPredicate, Dictionary<string, object> updates, int? rowLimit) =>
        rowLimit is null
            ? UpdateAffectedCount(rowPredicate, updates)
            : throw new NotSupportedException($"{GetType().Name} does not support a row-limited UPDATE (TOP n).");

    /// <summary>
    /// Deletes at most <paramref name="rowLimit"/> rows matching <paramref name="where"/> and returns them: the
    /// row-limited DELETE that a T-SQL <c>DELETE TOP (n)</c> is rewritten to (issue #941). A <see langword="null"/>
    /// limit is the unrestricted statement. The default implementation refuses a limit and
    /// <see cref="DataStructures.Table"/> and <see cref="SingleFileTable"/> implement it.
    /// </summary>
    /// <param name="where">The where clause string.</param>
    /// <param name="rowLimit">The most rows to delete, or <see langword="null"/> for all of them.</param>
    /// <returns>The rows that were deleted (pre-delete values).</returns>
    List<Dictionary<string, object>> DeleteAffectedRows(string? where, int? rowLimit) =>
        rowLimit is null
            ? DeleteAffectedRows(where)
            : throw new NotSupportedException($"{GetType().Name} does not support a row-limited DELETE (TOP n).");

    /// <summary>
    /// Deletes at most <paramref name="rowLimit"/> rows for which <paramref name="rowPredicate"/> is true and returns
    /// them: the predicate form, for a row-limited DELETE whose WHERE holds a subquery. The default implementation
    /// refuses a limit; <see cref="DataStructures.Table"/> and <see cref="SingleFileTable"/> implement it.
    /// </summary>
    /// <param name="rowPredicate">The predicate a row must satisfy.</param>
    /// <param name="rowLimit">The most rows to delete, or <see langword="null"/> for all of them.</param>
    /// <returns>The rows that were deleted (pre-delete values).</returns>
    List<Dictionary<string, object>> DeleteAffectedRows(Func<Dictionary<string, object>, bool> rowPredicate, int? rowLimit) =>
        rowLimit is null
            ? DeleteAffectedRows(rowPredicate)
            : throw new NotSupportedException($"{GetType().Name} does not support a row-limited DELETE (TOP n).");

    /// <summary>
    /// Finds a single row by primary key value, bypassing SQL parsing.
    /// Returns null if not found.
    /// </summary>
    /// <param name="key">The primary key value.</param>
    /// <returns>The matching row or null.</returns>
    Dictionary<string, object>? FindByPrimaryKey(object key);

    /// <summary>
    /// Finds rows matching a value in the specified indexed column, bypassing SQL parsing.
    /// Requires a hash index on the column.
    /// </summary>
    /// <param name="column">The indexed column name.</param>
    /// <param name="value">The value to search for.</param>
    /// <returns>Matching rows.</returns>
    List<Dictionary<string, object>> FindByIndex(string column, object value);

    /// <summary>
    /// Updates a single row identified by primary key, bypassing SQL parsing.
    /// Returns true if a row was found and updated.
    /// </summary>
    /// <param name="key">The primary key value.</param>
    /// <param name="updates">The column updates to apply.</param>
    /// <returns>True if a row was updated.</returns>
    bool UpdateByPrimaryKey(object key, Dictionary<string, object> updates);

    /// <summary>
    /// Deletes a single row identified by primary key, bypassing SQL parsing.
    /// Returns true if a row was found and deleted.
    /// </summary>
    /// <param name="key">The primary key value.</param>
    /// <returns>True if a row was deleted.</returns>
    bool DeleteByPrimaryKey(object key);

    /// <summary>
    /// Creates a hash index on the specified column for fast WHERE clause lookups.
    /// </summary>
    /// <param name="columnName">The column name to index.</param>
    void CreateHashIndex(string columnName);

    /// <summary>
    /// Creates a named hash index on the specified column.
    /// Supports SQL syntax: CREATE INDEX idx_name ON table(column).
    /// </summary>
    /// <param name="indexName">The index name (e.g., "idx_email").</param>
    /// <param name="columnName">The column name to index (e.g., "email").</param>
    /// <param name="isUnique">Whether to enforce uniqueness (default: false).</param>
    void CreateHashIndex(string indexName, string columnName, bool isUnique = false);

    /// <summary>
    /// Checks if a hash index exists for the specified column.
    /// </summary>
    /// <param name="columnName">The column name.</param>
    /// <returns>True if index exists.</returns>
    bool HasHashIndex(string columnName);

    /// <summary>
    /// Registers the automatic hash index for <paramref name="columnName"/> the first time an operation
    /// filters on that column, and reports whether a hash index can serve such a lookup (§9 row 5).
    /// Implementations without automatic hash indexes (the single-file table) answer <c>false</c>.
    /// </summary>
    /// <param name="columnName">The column a filtered operation targets.</param>
    /// <returns>True when a hash index serves this column — already registered, or just registered.</returns>
    bool EnsureAutoHashIndexRegistered(string columnName) => false;

    /// <summary>
    /// Gets hash index statistics for a column.
    /// </summary>
    /// <param name="columnName">The column name.</param>
    /// <returns>Index statistics or null if no index exists.</returns>
    (int UniqueKeys, int TotalRows, double AvgRowsPerKey)? GetHashIndexStatistics(string columnName);

    /// <summary>
    /// Increments the usage count for a column in WHERE clauses.
    /// </summary>
    /// <param name="columnName">The column name.</param>
    void IncrementColumnUsage(string columnName);

    /// <summary>
    /// Gets the column usage statistics.
    /// </summary>
    /// <returns>Dictionary of column names to usage counts.</returns>
    IReadOnlyDictionary<string, long> GetColumnUsage();

    /// <summary>
    /// Tracks usage for all columns (e.g., SELECT *).
    /// </summary>
    void TrackAllColumnsUsage();

    /// <summary>
    /// Tracks usage for a specific column.
    /// </summary>
    /// <param name="columnName">The column name.</param>
    void TrackColumnUsage(string columnName);

    /// <summary>
    /// Removes a hash index for the specified column.
    /// </summary>
    /// <param name="columnName">The column name.</param>
    /// <returns>True if index was removed, false if it didn't exist.</returns>
    bool RemoveHashIndex(string columnName);

    /// <summary>
    /// Optionally rebuilds one index by its declared name or indexed column, preserving row-scan equivalence.
    /// Implementations without a physical index return false; the optional maintenance policy never calls this
    /// unless explicitly enabled.
    /// </summary>
    /// <param name="indexNameOrColumn">The declared index name or indexed column name.</param>
    /// <returns>True when a physical index was rebuilt.</returns>
    bool RebuildIndexForMaintenance(string indexNameOrColumn) => false;

    /// <summary>
    /// Clears all indexes (hash indexes, registrations, and state).
    /// Used when table is dropped or recreated to ensure complete cleanup.
    /// This prevents stale/corrupt index data from being read after DDL operations.
    /// </summary>
    void ClearAllIndexes();

    /// <summary>
    /// Gets the cached row count (O(1) operation).
    /// Returns -1 if cache is not initialized.
    /// ✅ PERFORMANCE: Avoids expensive full table scan in GetDatabaseStatistics()
    /// </summary>
    /// <returns>Number of rows in the table, or -1 if not cached.</returns>
    long GetCachedRowCount();

    /// <summary>
    /// Refreshes the cached row count by doing a full table scan.
    /// Call this once after loading the table from disk.
    /// </summary>
    void RefreshRowCount();

    /// <summary>
    /// Creates a B-tree index on the specified column for range queries.
    /// Supports: WHERE column &gt; value, WHERE column BETWEEN x AND y, ORDER BY column.
    /// </summary>
    /// <param name="columnName">The column name to index.</param>
    void CreateBTreeIndex(string columnName);

    /// <summary>
    /// Creates a named B-tree index on the specified column.
    /// Supports SQL syntax: CREATE INDEX idx_name ON table(column) USING BTREE.
    /// </summary>
    /// <param name="indexName">The index name (e.g., "idx_age_btree").</param>
    /// <param name="columnName">The column name to index (e.g., "age").</param>
    /// <param name="isUnique">Whether to enforce uniqueness (default: false).</param>
    void CreateBTreeIndex(string indexName, string columnName, bool isUnique = false);

    /// <summary>
    /// Checks if a B-tree index exists for the specified column.
    /// </summary>
    /// <param name="columnName">The column name.</param>
    /// <returns>True if B-tree index exists.</returns>
    bool HasBTreeIndex(string columnName);

    /// <summary>
    /// Flushes all pending writes to disk.
    /// Ensures INSERT/UPDATE/DELETE operations are persisted.
    /// </summary>
    void Flush();

    /// <summary>
    /// Adds a new column to the table schema.
    /// Used for ALTER TABLE ADD COLUMN operations.
    /// </summary>
    /// <param name="columnDef">The column definition to add.</param>
    void AddColumn(ColumnDefinition columnDef);

    /// <summary>
    /// Drops a column from the table schema and removes its data from all rows.
    /// Used for ALTER TABLE DROP COLUMN operations.
    /// </summary>
    /// <param name="columnName">The name of the column to drop (case-insensitive).</param>
    void DropColumn(string columnName);

    /// <summary>
    /// Renames a column in the table schema.
    /// Used for ALTER TABLE RENAME COLUMN operations.
    /// </summary>
    /// <param name="oldName">The current column name (case-insensitive).</param>
    /// <param name="newName">The new column name.</param>
    void RenameColumn(string oldName, string newName);

    /// <summary>
    /// Sets an extensible metadata value on this table.
    /// Used by optional features such as vector indexes.
    /// </summary>
    /// <param name="key">The metadata key (case-insensitive).</param>
    /// <param name="value">The metadata value.</param>
    void SetMetadata(string key, object value);

    /// <summary>
    /// Gets an extensible metadata value, or null if not found.
    /// </summary>
    /// <param name="key">The metadata key (case-insensitive).</param>
    /// <returns>The metadata value, or null.</returns>
    object? GetMetadata(string key);

    /// <summary>
    /// Removes an extensible metadata entry.
    /// </summary>
    /// <param name="key">The metadata key.</param>
    /// <returns>True if the entry was removed.</returns>
    bool RemoveMetadata(string key);

    // ── Layout lifecycle and write-batch members ────────────────────────────
    // Defaults keep third-party and test-double implementations source-compatible; the concrete
    // single-file and directory tables override the members that drive their storage.

    /// <summary>Gets whether this table uses the single-file layout's name-keyed storage blocks and schema persistence.</summary>
    bool UsesSingleFileStorage => false;

    /// <summary>
    /// Materialises the rows a simple SELECT matches as <see cref="StructRow"/> values when the layout keeps a decoded
    /// cache rather than record pages. Returns <see langword="null"/> when the layout has no cache-backed struct path.
    /// </summary>
    /// <param name="where">The simple condition, or <see langword="null"/> for every row.</param>
    /// <returns>The materialised rows, or <see langword="null"/>.</returns>
    List<StructRow>? MaterializeStructRows(string? where) => null;

    /// <summary>Gets or sets whether writes flush immediately. Defaults to <see langword="true"/>.</summary>
    bool AutoFlush { get => true; set { _ = value; /* Intentionally ignored in this implementation. */ } }

    /// <summary>Gets whether this table is inside a table-level transaction. Defaults to <see langword="false"/>.</summary>
    bool IsInTransaction => false;

    /// <summary>Begins a table-level transaction (no-op for a table without one).</summary>
    void BeginTransaction() { }

    /// <summary>Commits a table-level transaction (no-op for a table without one).</summary>
    void CommitTransaction() { }

    /// <summary>Rolls back a table-level transaction (no-op for a table without one).</summary>
    void RollbackTransaction() { }

    /// <summary>Persists the restored cache after a rollback (no-op for a table without one).</summary>
    void PersistRestoredStateAfterRollback() { }

    /// <summary>Reloads the in-memory cache from storage (no-op for a table without one).</summary>
    void ReloadFromStorage() { }

    /// <summary>Flushes the table's cached rows to storage. Defaults to <see cref="Flush()"/>.</summary>
    void FlushCache() => Flush();

    /// <summary>
    /// Applies a batch of primary-key-keyed updates to the table. Defaults to a no-op for implementations without a
    /// cached-row batch path.
    /// </summary>
    /// <param name="updates">The updates keyed by primary-key value.</param>
    void UpdateBatch(Dictionary<object, Dictionary<string, object>> updates) { }

    /// <summary>Gets whether a multi-row statement may take the batched INSERT path.</summary>
    bool CanUseBatchedInsert => false;

    /// <summary>
    /// Renames the table's persisted storage identity, returning the resulting table. Defaults to refusing because a
    /// table without a name-keyed storage identity only needs its in-memory catalogue entry re-keyed.
    /// </summary>
    /// <param name="newName">The new table name.</param>
    /// <returns>The table under the new name.</returns>
    ITable RenameStorageTable(string newName) =>
        throw new NotSupportedException($"{GetType().Name} does not support a storage-level rename.");

    /// <summary>Moves an open table-level transaction from <paramref name="source"/> to this table.</summary>
    /// <param name="source">The table whose transaction state moves here.</param>
    void TakeTransactionFrom(ITable source) { }

    /// <summary>
    /// Finds the row key of a stored row that conflicts with <paramref name="row"/> on a unique key or the primary key.
    /// Used by the shared <c>ON CONFLICT</c> / <c>INSERT OR IGNORE|REPLACE</c> paths.
    /// </summary>
    /// <param name="row">The row about to be inserted.</param>
    /// <param name="conflictTargetColumns">The <c>ON CONFLICT (columns)</c> target, or <see langword="null"/> for any key.</param>
    /// <returns>The conflicting row's primary-key value, or <see langword="null"/>.</returns>
    object? FindConflictingKey(Dictionary<string, object> row, IReadOnlyList<string>? conflictTargetColumns = null) => null;

    /// <summary>Whether inserting <paramref name="row"/> conflicts with a stored row on a unique key or primary key.</summary>
    /// <param name="row">The row about to be inserted.</param>
    /// <returns><see langword="true"/> when the insert would conflict.</returns>
    bool InsertWouldConflict(Dictionary<string, object> row) => false;

    /// <summary>
    /// Deletes every stored row that conflicts with <paramref name="row"/> on a unique key or primary key, returning
    /// the number of rows removed. Implements SQLite's <c>INSERT OR REPLACE</c> conflict policy.
    /// </summary>
    /// <param name="row">The row about to be inserted.</param>
    /// <returns>The number of conflicting rows removed.</returns>
    int DeleteRowsConflictingWithInsert(Dictionary<string, object> row) => 0;

    // ── Private helper singleton ─────────────────────────────────────────────

    /// <summary>
    /// No-op <see cref="IIndex{TKey,TValue}"/> singleton returned by the default
    /// <see cref="Index"/> property implementation.
    /// </summary>
    private sealed class NullIndex : IIndex<string, long>
    {
        internal static readonly NullIndex Instance = new();
        public void Insert(string key, long value) { }
        public (bool Found, long Value) Search(string key) => (false, 0);
        public bool Delete(string key) => false;
        public void Clear() { }
    }
}
