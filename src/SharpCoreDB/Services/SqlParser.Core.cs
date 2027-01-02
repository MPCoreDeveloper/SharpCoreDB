// <copyright file="SqlParser.Core.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Storage;

/// <summary>
/// Simple SQL parser and executor - Core class with fields and interface implementation.
/// SPLIT INTO PARTIAL CLASSES FOR MAINTAINABILITY:
/// - SqlParser.Core.cs: Core class definition, fields, constructor, and public interface methods
/// - SqlParser.DDL.cs: CREATE TABLE, CREATE INDEX, DROP, ALTER operations
/// - SqlParser.DML.cs: INSERT, UPDATE, DELETE, SELECT, EXPLAIN operations
/// - SqlParser.Helpers.cs: Helper methods for parameter binding, value parsing, etc.
/// 
/// SECURITY WARNING: This parser has basic SQL injection protections but is NOT fully safe.
/// Always use parameterized queries for untrusted input. Never use string concatenation or interpolation.
/// 
/// SAFE PATTERNS:
///   - ExecuteSQL(sql, parameters) with Dictionary parameters
///   - Use @paramName or ? placeholders in SQL
/// 
/// UNSAFE PATTERNS (DO NOT USE):
///   - String interpolation: $"SELECT * FROM users WHERE name = '{userName}'"
///   - String concatenation: "DELETE FROM users WHERE id = " + userId
/// 
/// See SECURITY.md for detailed security guidelines.
/// 
/// ENHANCED PARSER:
/// This parser now includes enhanced parsing capabilities through EnhancedSqlParser:
///   - Support for RIGHT JOIN, FULL OUTER JOIN
///   - Subqueries in FROM and WHERE clauses
///   - Advanced error recovery
///   - Multiple SQL dialect support
/// Use ParseWithEnhancedParser() for complex queries.
/// </summary>
public partial class SqlParser(Dictionary<string, ITable> tables, string dbPath, IStorage storage, bool isReadOnly = false, QueryCache? queryCache = null, DatabaseConfig? config = null) : ISqlParser
{
    private readonly Dictionary<string, ITable> tables = tables;
    private readonly string dbPath = dbPath;
    private readonly IStorage storage = storage;
    private readonly bool isReadOnly = isReadOnly;
    private readonly QueryCache? queryCache = queryCache;
    private readonly DatabaseConfig? config = config;

    /// <summary>
    /// The owning Database instance. Set by Database after parser creation so that
    /// DDL-created tables can be wired with the database reference for last_insert_rowid tracking.
    /// </summary>
    internal Database? Database { get; set; }

    /// <summary>
    /// The database handle this parser serves, on either storage layout. Set by the owning database so a T-SQL
    /// function can read the state that lives there — <c>@@TRANCOUNT</c> asks
    /// <see cref="Interfaces.IDatabase.IsBatchUpdateActive"/> (issue #942).
    /// </summary>
    internal Interfaces.IDatabase? HostDatabase { get; set; }

    // Wraps storage in a factory so DDL can create tables without being hard-coupled to IStorage.
    // Set once in the primary constructor; the DML-only constructor leaves this null (DDL will throw).
    private readonly ITableFactory _tableFactory = new DirectoryTableFactory(storage);

    /// <summary>
    /// Creates a <see cref="SqlParser"/> backed by an explicit <see cref="ITableFactory"/>.
    /// This constructor supports full DDL (CREATE/DROP TABLE) using whatever storage the factory
    /// provides — for example a <c>SingleFileTableFactory</c> for <c>.scdb</c> databases.
    /// </summary>
    /// <param name="tables">The live table dictionary shared with the owning database.</param>
    /// <param name="dbPath">Database path (used for error messages and index file paths).</param>
    /// <param name="tableFactory">Factory used to create new tables during DDL execution.</param>
    /// <param name="isReadOnly">Whether the database is opened read-only.</param>
    /// <param name="queryCache">Optional shared query cache.</param>
    /// <param name="config">Optional database configuration.</param>
    internal SqlParser(Dictionary<string, ITable> tables, string dbPath, ITableFactory tableFactory, bool isReadOnly = false, QueryCache? queryCache = null, DatabaseConfig? config = null)
        : this(tables, dbPath, (IStorage)null, isReadOnly, queryCache, config)
    {
        // Override the directory-mode factory set by the primary constructor with the provided one.
        _tableFactory = tableFactory ?? throw new ArgumentNullException(nameof(tableFactory));
    }

    /// <summary>
    /// Creates a <see cref="SqlParser"/> that can execute DML and SELECT statements against an
    /// existing table dictionary.  DDL operations (CREATE/DROP TABLE) are not supported via this
    /// constructor because no storage provider is available to persist new table files.
    /// </summary>
    /// <param name="tables">The populated table dictionary (e.g. from <see cref="SingleFileDatabase"/>).</param>
    /// <param name="dbPath">Database path (used for error messages and index file paths).</param>
    /// <param name="isReadOnly">Whether the database is opened read-only.</param>
    /// <param name="queryCache">Optional shared query cache.</param>
    /// <param name="config">Optional database configuration.</param>
    internal SqlParser(Dictionary<string, ITable> tables, string dbPath, bool isReadOnly = false, QueryCache? queryCache = null, DatabaseConfig? config = null)
        : this(tables, dbPath, (IStorage)null, isReadOnly, queryCache, config)
    {
        // No factory: DDL is not available without a storage provider.
        _tableFactory = null;
    }

    /// <summary>
    /// Number of rows changed by the last DML statement — for <c>CHANGES()</c> and for <c>IDatabase.GetLastChanges</c>
    /// (the ADO.NET / EF Core affected-row count).
    /// <para>
    /// Issue #923: eight connections running the same conditional <c>UPDATE … WHERE id = 1 AND owner IS NULL</c>
    /// updated the row once and every one of them got <c>0</c> affected rows (single-file; the directory layout had the
    /// same race, it just lost it less often). The counter was one plain field on the parser — and the parser is one
    /// instance per database engine, shared by every connection in the process (#918, <c>SharedDatabasePool</c>) — so
    /// the reader of <c>GetLastChanges()</c> read whatever statement ran last in the whole process, not its own. The
    /// caller reads the count after its statement returns, outside the statement lock, so the winner's
    /// <c>1</c> was overwritten by the next loser's <c>0</c> before it could be read.
    /// </para>
    /// <para>
    /// The count is therefore per <b>connection</b>, as SQLite's <c>changes()</c> is: the provider sets its connection
    /// object in <see cref="SqlConnectionScope"/> for the duration of a command, and this parser keeps one counter per
    /// token (<see cref="_connectionChanges"/>) beside a per-thread fallback for callers that reach the engine directly.
    /// The first fix was per thread only, which answered <c>SELECT CHANGES()</c> with the wrong count whenever the
    /// connection ran its next command on another thread after an <c>await</c> (issue #923 follow-up, the reporter's
    /// run: 4 of 20 runs right); a connection token survives the thread change, and two connections on one engine no
    /// longer read each other's count either.
    /// </para>
    /// </summary>
    private readonly ThreadLocal<int> _lastChanges = new(static () => 0);

    /// <summary>The per-connection counts: one box per connection token of <see cref="SqlConnectionScope"/>, held weakly.</summary>
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, System.Runtime.CompilerServices.StrongBox<int>> _connectionChanges = new();

    /// <summary>
    /// Gets the number of rows affected by the most recently executed DML statement of the current connection — or, for
    /// a caller with no connection scope (a direct <c>IDatabase</c> call), of this thread (INSERT/UPDATE/DELETE).
    /// Returns 0 for DDL and for statements that affected no rows.
    /// </summary>
    public int LastChanges
    {
        get => SqlConnectionScope.Current is { } token && _connectionChanges.TryGetValue(token, out var box)
            ? box.Value
            : _lastChanges.Value;
        private set
        {
            _lastChanges.Value = value;
            if (SqlConnectionScope.Current is { } token)
            {
                _connectionChanges.GetOrCreateValue(token).Value = value;
            }
        }
    }

    /// <summary>
    /// Cumulative number of rows changed since the connection was opened (for TOTAL_CHANGES() function).
    /// </summary>
    private int _totalChanges;

    /// <summary>
    /// Gets the number of rows changed since the connection was opened (for TOTAL_CHANGES()).
    /// </summary>
    internal int TotalChanges => _totalChanges;

    /// <summary>
    /// Row ID of the last inserted row (for LAST_INSERT_ROWID() function).
    /// </summary>
    private long _lastInsertRowId;

    /// <summary>
    /// Records the last inserted row id on the parser and on the owning database handle (directory or single-file),
    /// so <see cref="Interfaces.IDatabase.GetLastInsertRowId"/> agrees on both storage layouts (issue #1280).
    /// </summary>
    /// <param name="rowId">The row id of the inserted row.</param>
    private void PublishLastInsertRowId(long rowId)
    {
        _lastInsertRowId = rowId;

        if (HostDatabase is SharpCoreDB.SingleFileDatabase singleFile)
        {
            singleFile.SetLastInsertRowId(rowId);
        }

        if (HostDatabase is SharpCoreDB.Database directory)
        {
            directory.SetLastInsertRowId(rowId);
        }
        else if (Database is not null && !ReferenceEquals(Database, HostDatabase))
        {
            Database.SetLastInsertRowId(rowId);
        }
    }

    /// <summary>
    /// Gets the row ID of the last inserted row (for LAST_INSERT_ROWID()).
    /// </summary>
    internal long LastInsertRowId => _lastInsertRowId;

    /// <summary>
    /// Temporary query buffer for statements that return rows from non-SELECT operations (e.g., DML RETURNING).
    /// </summary>
    private List<Dictionary<string, object>> _pendingQueryResults = [];

    /// <summary>
    /// Optional vector query optimizer supplied by the VectorSearch module.
    /// <para>
    /// When set, the planner detects <c>ORDER BY vec_distance_*(col, vector) LIMIT k</c> and
    /// <c>CREATE VECTOR INDEX</c> routes them to a vector index instead of a full table scan.
    /// </para>
    /// <para>
    /// This is a per-parser instance member, not a static one. It used to be
    /// <c>internal static</c>, which made the extension point unreachable in practice: an
    /// <c>internal</c> static on an <c>internal</c> class cannot be assigned by another assembly
    /// (SharpCoreDB.VectorSearch registers <see cref="IVectorQueryOptimizer"/> with the DI
    /// container, it cannot see this type), and no code inside this assembly ever assigned it
    /// either. Every call site was therefore a null-conditional no-op, in both directions:
    /// <c>CREATE VECTOR INDEX</c> built nothing and <c>ORDER BY vec_distance_*</c> never reached
    /// the optimizer. <see cref="Database"/> resolves the registered optimizer from its service
    /// provider and attaches it here (see <c>Database.GetSharedSqlParser</c>).
    /// </para>
    /// <para>
    /// Public since issue #1056 finding 3, together with <see cref="SetVectorQueryOptimizer"/>: the
    /// registration path used to be internal, so a host with several databases could reach only the
    /// process-wide optimizer the DI container holds. <see cref="Interfaces.IDatabase.SetVectorQueryOptimizer"/>
    /// is the hook for an open database; this property tells a host which optimizer a parser it built itself carries.
    /// </para>
    /// </summary>
    public IVectorQueryOptimizer? VectorQueryOptimizer { get; private set; }

    /// <summary>
    /// Attaches the optional vector query optimizer for this parser instance.
    /// Called by <see cref="Database"/> when the shared parser is created, with the
    /// <see cref="IVectorQueryOptimizer"/> registered by <c>AddVectorSupport()</c> (if any) or the one the host
    /// installed with <see cref="Interfaces.IDatabase.SetVectorQueryOptimizer"/>.
    /// </summary>
    /// <param name="optimizer">The optimizer to use, or <see langword="null"/> for none.</param>
    /// <remarks>
    /// Public since issue #1056 finding 3: a host that builds its own parser (or wraps the engine) could not attach an
    /// optimizer before, because the setter was internal. Prefer
    /// <see cref="Interfaces.IDatabase.SetVectorQueryOptimizer"/> when the database owns the parser.
    /// </remarks>
    public void SetVectorQueryOptimizer(IVectorQueryOptimizer? optimizer)
    {
        this.VectorQueryOptimizer = optimizer;

        // Issue #963: every table this parser already drives starts reporting its writes to the optimizer, so a live
        // vector index keeps up with INSERT/UPDATE/DELETE without a reopen. Tables created later are attached in
        // ExecuteCreateTable; a table the parser never touched has none and its index artifact is discarded on close.
        foreach (var table in this.tables.Values)
        {
            table.VectorQueryOptimizer = optimizer;
        }
    }

    /// <summary>
    /// Attaches this parser's vector optimizer to a table it drives (issue #963), so the table's write paths report row
    /// changes to the live vector index.
    /// </summary>
    /// <param name="table">The table the parser created or adopted.</param>
    private void AttachVectorOptimizer(ITable table) => table.VectorQueryOptimizer = this.VectorQueryOptimizer;

    /// <summary>
    /// Called after <c>CREATE VECTOR INDEX</c> built an index, so the owner can remember which rows that build consumed.
    /// </summary>
    /// <remarks>
    /// The parser builds the index; the database owns the artifact. Without this the persistence pass cannot tell a graph
    /// that matches the table from one an insert has left behind, and a close would re-stamp a stale graph with the current
    /// fingerprint — which is exactly the state the artifact's fingerprint check exists to prevent.
    /// </remarks>
    internal Action<string, string>? VectorIndexBuiltCallback { get; set; }

    /// <inheritdoc />
    public void Execute(string sql, IWAL? wal = null)
    {
        sql = SqlStatementText.Normalize(sql);   // a comment is whitespace
        if (TryExecuteTsqlDeclaration(sql, wal))
        {
            return;
        }

        sql = PreprocessPostgresSql(sql);
        sql = PreprocessTSqlSql(sql);
        ParameterBinder.ThrowIfPositionalUnbound(sql, null);
        // Fast path for statements without parameters (the common ExecuteSQL call): tokenize through
        // the query cache and dispatch directly. The previous form allocated an empty
        // Dictionary<string, object?> per statement only to hand it to the binding layer, which skips
        // binding entirely when the parameter set is empty.
        // §11 instrumentation (2026-09-16): tokenisation is the last un-stamped region on the single-row path.
        // `classify` measured 0.03 µs/statement and is excluded, so this split (a whole-statement Split plus the
        // query-cache lookup) and the word extraction in ExecuteInternal are the remaining candidates.
        long splitStart = SharpCoreDB.Diagnostics.WritePathProfiler.Stamp();
        string[] parts;
        if (this.queryCache != null)
        {
            // NOTE (2026-09-16): the factory is `static` and reads `key` rather than a captured `sql`. At this site
            // the key *is* the statement text, so the two are interchangeable and the entry is a pure function of its
            // key. A capturing lambda allocated a display class per call purely to build a value that already
            // depended only on the key.
            var entry = this.queryCache.GetOrAdd(sql, static key => new QueryCache.CachedQuery
            {
                Sql = key,
                Parts = SqlLiteralScanner.SplitStatement(key),
                CachedAt = DateTime.UtcNow
            });
            parts = entry.Parts;
        }
        else
        {
            parts = SqlLiteralScanner.SplitStatement(sql);
        }

        SharpCoreDB.Diagnostics.WritePathProfiler.Add(
            SharpCoreDB.Diagnostics.WritePathProfiler.Stage.StmtSplit, splitStart);

        this.ExecuteInternal(sql, parts, wal);
    }

    /// <inheritdoc />
    public void Execute(string sql, Dictionary<string, object?> parameters, IWAL? wal = null)
    {
        sql = SqlStatementText.Normalize(sql);   // a comment is whitespace
        if (TryExecuteTsqlDeclaration(sql, wal))
        {
            return;
        }

        sql = PreprocessPostgresSql(sql);
        TryNormalizePostgresParameters(ref sql, ref parameters);
        sql = PreprocessTSqlSql(sql);
        ParameterBinder.ThrowIfPositionalUnbound(sql, parameters);
        string? originalSql = null;
        if (parameters != null && parameters.Count > 0)
        {
            // Issue #674, step 2: an INSERT / UPDATE whose values are parameters or literals builds its row (or its SET
            // values) from the parameter objects — the values never become statement text. Every other shape keeps the
            // binder below.
            if (TryExecuteDmlWithParameters(sql, parameters, wal))
            {
                return;
            }

            originalSql = sql;
            sql = SqlParser.BindParameters(sql, parameters);
        }

        string[] parts;
        // §5.5 instrumentation (2026-09-27, session 72): the parameterized overload does the same tokenisation
        // work as the single-argument one and had no stamp, so its split/query-cache share was invisible.
        // Binding stays outside it: BindParameters is a different cost and the stage means tokenisation.
        long stmtSplitStart = SharpCoreDB.Diagnostics.WritePathProfiler.Stamp();
        if (this.queryCache != null)
        {
            // PERF: reuse the cache's tokenized Parts on the hot path. For non-parameterized
            // queries the cache key IS the SQL text, so the cached Parts are exactly the
            // tokens of `sql` — this avoids a per-call Trim().Split() (string[] + one string
            // per token). Parameterized queries embed distinct values into the text per call,
            // so the cached entry (keyed by the unbound SQL) may hold a different binding's
            // tokens — in that case the bound text is tokenized here (as before).
            // NOTE (2026-09-16): this factory must keep capturing `sql` and cannot be `static`, because the key here
            // is `originalSql ?? sql`: when parameters were bound, `sql` is the *bound* text while the key is the
            // unbound template, so key and sql are not interchangeable at this site. (Consequence observed while
            // making the other three sites static: a parameterized call can leave bound tokens cached under the
            // template key. Recorded in plan §11 as observed, not changed here.)
            var entry = this.queryCache.GetOrAdd(originalSql ?? sql, key =>
                new QueryCache.CachedQuery
                {
                    Sql = key,
                    Parts = SqlLiteralScanner.SplitStatement(sql),
                    CachedAt = DateTime.UtcNow
                });

            parts = originalSql is null
                ? entry.Parts
                : SqlLiteralScanner.SplitStatement(sql);
        }
        else
        {
            parts = SqlLiteralScanner.SplitStatement(sql);
        }
        SharpCoreDB.Diagnostics.WritePathProfiler.Add(SharpCoreDB.Diagnostics.WritePathProfiler.Stage.StmtSplit, stmtSplitStart);
        
        this.ExecuteInternal(sql, parts, wal);
    }

    /// <summary>
    /// Executes a prepared statement with the cached query plan.
    /// </summary>
    /// <param name="plan">The cached query plan.</param>
    /// <param name="parameters">The parameters to bind.</param>
    /// <param name="wal">The WAL instance.</param>
    public void Execute(CachedQueryPlan plan, Dictionary<string, object?> parameters, IWAL? wal = null)
    {
        var sql = plan.Sql;
        ParameterBinder.ThrowIfPositionalUnbound(sql, parameters);
        if (parameters != null && parameters.Count > 0)
        {
            // Issue #674, step 2: see Execute(sql, parameters, wal).
            if (TryExecuteDmlWithParameters(sql, parameters, wal))
            {
                return;
            }

            sql = SqlParser.BindParameters(sql, parameters);
        }
        // REMOVED: SanitizeSql was breaking string literals by doubling ALL quotes including delimiters
        // For queries without parameters, we trust the input SQL as-is
        // SQL injection protection should be handled at the application layer via parameterized queries

        this.ExecuteInternal(sql, plan.Parts, wal);
    }

    /// <summary>
    /// Executes a query and returns the results.
    /// </summary>
    /// <param name="sql">The SQL query.</param>
    /// <param name="parameters">The parameters.</param>
    /// <returns>The query results.</returns>
    public List<Dictionary<string, object>> ExecuteQuery(string sql, Dictionary<string, object?>? parameters = null)
    {
        sql = SqlStatementText.Normalize(sql);   // a comment is whitespace
        ParameterBinder.ThrowIfPositionalUnbound(sql, parameters);
        // Issue #674 step 1: the values are NOT rendered into the statement here. The template keeps its `@name`
        // placeholders and the dictionary travels with it to the SELECT path, which hands the dictionary to the
        // statement evaluator (the AST path) instead of the parser reading the value back out of the text. A statement
        // that path cannot read falls back to rendering inside ExecuteSelectQuery, so the values still never reach it
        // by accident.
        bool hasParams = parameters is { Count: > 0 };
        // ✅ CRITICAL FIX: Split on ALL whitespace (space, tab, newline, CR, etc.) to handle multi-line SQL correctly.
        // PERF: reuse the cache's tokenized Parts for non-parameterized queries (the cache key
        // is the SQL text itself); a parameterized call tokenizes its template per call.
        // (Static factory reading `key`: same reasoning as Execute(sql, wal) — the key is the SQL text here.)
        string[] parts = this.queryCache is not null && !hasParams
            ? this.queryCache.GetOrAdd(sql, static key =>
                new QueryCache.CachedQuery
                {
                    Sql = key,
                    Parts = SqlLiteralScanner.SplitStatement(key),
                    CachedAt = DateTime.UtcNow
                }).Parts
            : SqlLiteralScanner.SplitStatement(sql);
        return NormalizeTemporalRows(this.ExecuteQueryInternal(sql, parts, noEncrypt: false, parameters));
    }

    /// <summary>
    /// Executes a query and returns the results with optional encryption bypass.
    /// </summary>
    /// <param name="sql">The SQL query.</param>
    /// <param name="parameters">The parameters.</param>
    /// <param name="noEncrypt">If true, bypasses encryption for this query.</param>
    /// <returns>The query results.</returns>
    public List<Dictionary<string, object>> ExecuteQuery(string sql, Dictionary<string, object?> parameters, bool noEncrypt)
    {
        sql = SqlStatementText.Normalize(sql);   // a comment is whitespace
        ParameterBinder.ThrowIfPositionalUnbound(sql, parameters);
        // Issue #674 step 1: the template travels with its dictionary; see the overload above.
        bool hasParams = parameters is { Count: > 0 };
        // ✅ CRITICAL FIX: Split on ALL whitespace (space, tab, newline, CR, etc.) to handle multi-line SQL correctly.
        // EF Core and other callers may pass SQL with newlines, which must be tokenized properly.
        // PERF: reuse the cache's tokenized Parts for non-parameterized queries (see ExecuteQuery above).
        // (Static factory reading `key`: same reasoning as Execute(sql, wal) — the key is the SQL text here.)
        string[] parts = this.queryCache is not null && !hasParams
            ? this.queryCache.GetOrAdd(sql, static key =>
                new QueryCache.CachedQuery
                {
                    Sql = key,
                    Parts = SqlLiteralScanner.SplitStatement(key),
                    CachedAt = DateTime.UtcNow
                }).Parts
            : SqlLiteralScanner.SplitStatement(sql);
        return NormalizeTemporalRows(this.ExecuteQueryInternal(sql, parts, noEncrypt, parameters));
    }

    /// <summary>
    /// Executes a query using a cached plan and returns the results.
    /// Skips tokenization/parsing on hot path.
    /// </summary>
    /// <param name="plan">The cached query plan.</param>
    /// <param name="parameters">Optional parameters to bind.</param>
    /// <returns>The query results.</returns>
    public List<Dictionary<string, object>> ExecuteQuery(CachedQueryPlan plan, Dictionary<string, object?>? parameters = null)
        => NormalizeTemporalRows(ExecuteQueryPlan(plan, parameters));

    /// <summary>
    /// Renders DateTime values in query result rows as ISO-8601 text (a date alone at midnight), so DATE/TIMESTAMP
    /// columns display the same on every culture, as ANSI SQL values do.
    /// </summary>
    private static List<Dictionary<string, object>> NormalizeTemporalRows(List<Dictionary<string, object>> rows)
    {
        foreach (var row in rows)
        {
            // Fast path: the common result set has no DATE/TIMESTAMP column, so it is skipped
            // without the keys snapshot below. The snapshot exists only because replacing a value
            // bumps the dictionary's version, which invalidates the enumerator — so it is only
            // needed once this row is known to actually hold a temporal value.
            if (!HasTemporalValue(row))
            {
                continue;
            }

            foreach (var key in new List<string>(row.Keys))
            {
                switch (row[key])
                {
                    case DateTime dateTime:
                        row[key] = SqlTemporalArithmetic.FormatForResult(dateTime);
                        break;
                    case DateTimeOffset offset:
                        row[key] = SqlTemporalArithmetic.FormatForResult(offset.DateTime);
                        break;
                }
            }
        }

        return rows;
    }

    /// <summary>
    /// Returns <c>true</c> when any column of <paramref name="row"/> holds a <see cref="DateTime"/> or
    /// <see cref="DateTimeOffset"/> that the temporal normalization would rewrite. Allocation-free scan: a manual
    /// <c>foreach</c> over the dictionary's struct value enumerator avoids the LINQ interface box/enumerator per row.
    /// </summary>
    private static bool HasTemporalValue(Dictionary<string, object> row)
    {
        foreach (var value in row.Values)
        {
            if (value is DateTime or DateTimeOffset)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Case-insensitive column-name probe over <paramref name="table"/>'s columns without a LINQ closure allocation.
    /// </summary>
    private static bool HasColumnIgnoringCase(SharpCoreDB.Interfaces.ITable table, ReadOnlySpan<char> name)
    {
        var columns = table.Columns;
        for (int i = 0; i < columns.Count; i++)
        {
            if (columns[i].AsSpan().Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private List<Dictionary<string, object>> ExecuteQueryPlan(CachedQueryPlan plan, Dictionary<string, object?>? parameters = null)
    {
        ParameterBinder.ThrowIfPositionalUnbound(plan.Sql, parameters);
        using var connection = SqlScalarExpression.UseConnection(this, plan);

        // v2 fast path: pre-parsed simple point-lookup plans skip parameter binding,
        // tokenization, and SQL re-parsing entirely on repeat executions.
        var simple = plan.SimpleSelect;
        if (simple is null)
        {
            simple = SimpleSelectPlan.TryCreate(plan.Parts);
            if (simple is not null)
                plan.SimpleSelect = simple;
        }

        if (simple is not null &&
            TryExecuteSimpleSelect(simple, parameters, out var fastResults))
        {
            // The point-lookup fast path scans the whole row; the SELECT list still has to be applied, or a
            // consumer that maps by ordinal reads the wrong column (parity with the general path below).
            // The simple plan admits only `SELECT *` or one bare column, so `SELECT *` needs no projection
            // at all, a plain bare column is copied by the one-column projection below, and anything else
            // (`o.*`, quoted or qualified tokens) goes through the general select-list projection.
            if (simple.IsSelectAll)
                return fastResults;

            var selectColumn = simple.SelectColumn;
            if (selectColumn is not null && DataStructures.SimpleSelectPlan.IsSimpleIdentifier(selectColumn))
                return ProjectSimpleBareColumn(fastResults, selectColumn);

            return ApplySelectListToRows(fastResults, plan.Parts[1]);
        }

        string sql;
        string[] parts;
        Dictionary<string, object?>? boundParameters = null;

        if (parameters != null && parameters.Count > 0)
        {
            // Issue #674 step 1: the cached plan holds the TEMPLATE, so hand the template and its dictionary to the
            // SELECT path instead of rendering the values into the text here. The path binds only when it has to
            // (a statement it cannot read, or a JOIN, which the legacy join executor answers).
            sql = plan.Sql;
            parts = plan.Parts.Length > 0 ? plan.Parts : SqlLiteralScanner.SplitStatement(sql);
            boundParameters = parameters;
        }
        else
        {
            // No parameters — reuse cached SQL and parts as-is
            // REMOVED: SanitizeSql was breaking string literals by doubling ALL quotes including delimiters
            sql = plan.Sql;
            parts = plan.Parts;
        }

        return this.ExecuteQueryInternal(sql, parts, noEncrypt: false, boundParameters);
    }

    /// <summary>
    /// Executes a pre-parsed simple point-lookup plan directly against the table.
    /// Returns false (falling back to the full parser) for any condition that cannot be
    /// handled with exact parity to the legacy string-based path.
    /// </summary>
    private bool TryExecuteSimpleSelect( // NOSONAR:S3776 - guarded fast-path cascade (indexed point lookup -> legacy WHERE-string fallback); each guard preserves exact parity with the parser and shares the fall-through
        SimpleSelectPlan simple,
        Dictionary<string, object?>? parameters,
        out List<Dictionary<string, object>> results)
    {
        // No spare empty list on the hot path: every `return true` below assigns `results`; `return false` callers
        // ignore the out parameter. (spec 019 T009 — one List allocation saved per cached point read.)
        results = null!;

        if (!this.tables.TryGetValue(simple.TableName, out var table))
            return false;

        // Issue #976 (outside review E.14): a plan with an ORDER BY belongs to the general path. The indexed
        // point-lookup branch below returns its rows in index order and never applied the plan's ordering (the
        // WHERE-string fallback sorted with the machine's culture instead of SQLite's comparison), so the same
        // statement came back in a different order with an index than without one, and in a different order for
        // `SELECT *` / one column than for two columns. Ordering is a correctness promise: the general path sorts
        // with SQLite's comparison for every shape.
        if (simple.OrderByColumn is not null)
            return false;

        // A WHERE name that is not one of the table's columns as written (a typo, another case, rowid) is the general
        // path's: it raises SQLite's "no such column" or resolves the name, where this path matched no row.
        if (simple.WhereColumn is not null && !table.Columns.Contains(simple.WhereColumn))
            return false;

        // A quoted name holding a doubled quote ("a""b") is read by the general path, which rewrites it to the bracketed
        // form (SqlParser.DoubledQuoteNames); this path trims the quotes and kept the doubled one, so it projected NULL.
        if (HasDoubledQuote(simple.SelectColumn) || HasDoubledQuote(simple.WhereColumn))
            return false;

        // A double-quoted select item that is not a column is SQLite's string literal, which the general path reads
        // (SqlParser.DoubleQuotedNames); this path projected NULL for it.
        if (simple.SelectColumn is { } selected && selected.StartsWith('"') &&
            !HasColumnIgnoringCase(table, SqlIdentifierScanner.IdentifierText(selected.AsSpan())))
            return false;

        // rowid, oid and _rowid_ read the INTEGER PRIMARY KEY, which the general path resolves (SqlParser.RowId); this
        // path refused the select item as "no such column".
        if (simple.SelectColumn is { } rowIdItem && rowIdItem[(rowIdItem.LastIndexOf('.') + 1)..] is var rowIdName &&
            IsRowIdName(rowIdName) && !table.Columns.Contains(rowIdName, StringComparer.OrdinalIgnoreCase))
            return false;

        // The hidden storage columns (_rowid, __scdb_vrowid) are read through the general path so the
        // SELECT list can request them; the simple path would return rows stripped of them.
        if (simple.SelectColumn is { } hiddenSelectItem &&
            IsHiddenStorageColumn(table, hiddenSelectItem[(hiddenSelectItem.LastIndexOf('.') + 1)..].Trim('"', '`', '[', ']')))
        {
            return false;
        }

        if (simple.WhereColumn is { } hiddenWhereColumn &&
            IsHiddenStorageColumn(table, hiddenWhereColumn.Trim('"', '`', '[', ']')))
        {
            return false;
        }

        if (simple.WhereColumn is not null)
        {
            // SQLite refuses a WHERE on a column the table does not have ("no such column: xs"); the fast path
            // answered no rows instead, indistinguishable from a filter that matched nothing.
            if (!IsPseudoColumnName(simple.WhereColumn) &&
                !IsSqlValueKeyword(simple.WhereColumn) &&
                !TryEvaluateCurrentTimeKeyword(simple.WhereColumn, out _) &&
                !HasColumnIgnoringCase(table, simple.WhereColumn.AsSpan()))
            {
                throw new InvalidOperationException(SqlErrors.NoSuchColumn(simple.WhereColumn));
            }

            // B8: direct hash-index point lookup for `WHERE indexed_col = @param|literal`. This
            // skips building a WHERE string and re-parsing it inside SelectInternal — the single
            // biggest overhead difference vs the Direct API (FindByIndex) on point reads.
            if (TryResolveWhereValue(simple, parameters, out var whereValue) &&
                whereValue is not null &&
                table is DataStructures.Table concrete)
            {
                // Issue #932: a covering index answers the lookup from its payload — no storage row is read when the
                // projection is covered by the index's INCLUDE columns. The covered path declines (and the row-reading
                // branch below answers) for every shape it does not own, and for an ORDER BY it does not apply.
                if (simple.OrderByColumn is null &&
                    simple.SelectColumn is { Length: > 0 } coveredColumn &&
                    concrete.TrySelectCoveredPointLookup(
                        simple.WhereColumn, whereValue, coveredColumn, out var coveredRows))
                {
                    if (simple.Offset.HasValue && simple.Offset.Value > 0)
                        coveredRows = [.. coveredRows.Skip(simple.Offset.Value)];

                    // Issue #1165: LIMIT 0 takes no rows; `> 0` skipped the clause and returned every row.
                    if (simple.Limit.HasValue && simple.Limit.Value >= 0)
                        coveredRows = [.. coveredRows.Take(simple.Limit.Value)];

                    results = coveredRows;
                    return true;
                }

                bool includeInternalRowId = !simple.IsSelectAll &&
                    string.Equals(simple.SelectColumn, Constants.PersistenceConstants.InternalRowIdColumnName, StringComparison.OrdinalIgnoreCase);
                if (concrete.TrySelectIndexedPointLookup(
                    simple.WhereColumn,
                    whereValue,
                    out var indexRows,
                    includeInternalRowId: includeInternalRowId))
                {
                    if (simple.Offset.HasValue && simple.Offset.Value > 0)
                        indexRows = [.. indexRows.Skip(simple.Offset.Value)];

                    // Issue #1165: LIMIT 0 takes no rows; `> 0` skipped the clause and returned every row.
                    if (simple.Limit.HasValue && simple.Limit.Value >= 0)
                        indexRows = [.. indexRows.Take(simple.Limit.Value)];

                    results = concrete.DeduplicateByPrimaryKey(indexRows);
                    if (!includeInternalRowId && concrete.HasInternalRowId)
                    {
                        // Multi-row indexed lookups carry _rowid for the PK de-duplication above; hide it now,
                        // as the general SELECT path does, before the row is returned.
                        for (int i = 0; i < results.Count; i++)
                        {
                            results[i].Remove(Constants.PersistenceConstants.InternalRowIdColumnName);
                        }
                    }

                    return true;
                }
            }

            // Fallback: build the WHERE string exactly like the legacy binder and let the table
            // scan/index machinery resolve it (non-indexed columns, non-binary collations, …).
            if (!TryBuildSimpleWhereStr(simple, parameters, out var whereStr))
                return false;

            var rows = table.Select(whereStr, simple.OrderByColumn, simple.OrderByAscending, noEncrypt: false);

            // Apply LIMIT/OFFSET exactly like the legacy ExecuteSelectQuery path.
            if (simple.Offset.HasValue && simple.Offset.Value > 0)
                rows = [.. rows.Skip(simple.Offset.Value)];

            // Issue #1165: LIMIT 0 takes no rows; `> 0` skipped the clause and returned every row.
            if (simple.Limit.HasValue && simple.Limit.Value >= 0)
                rows = [.. rows.Take(simple.Limit.Value)];

            results = table is DataStructures.Table concreteTable ? concreteTable.DeduplicateByPrimaryKey(rows) : rows;
            return true;
        }

        // No WHERE (full scan) — the legacy parser handles this shape.
        return false;
    }

    /// <summary>
    /// B8: resolves the simple-SELECT WHERE value as an object (parameter value or literal)
    /// for the direct hash-index point lookup.
    /// </summary>
    private static bool TryResolveWhereValue(
        SimpleSelectPlan simple,
        Dictionary<string, object?>? parameters,
        out object? value)
    {
        value = null;

        if (simple.WhereParameter is not null)
        {
            if (parameters is null || parameters.Count == 0)
                return false;

            if (!TryResolveParameterValue(parameters, simple.WhereParameter, out value))
                return false;

            return value is not null && value != DBNull.Value;
        }

        if (simple.WhereLiteral is not null)
        {
            var literal = simple.WhereLiteral;
            if (literal.Length >= 2 &&
                ((literal[0] == '\'' && literal[^1] == '\'') ||
                 (literal[0] == '"' && literal[^1] == '"')))
            {
                literal = literal[1..^1];
            }

            value = literal;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Resolves a parameter token ("@name", "name", or ":name") against the supplied dictionary.
    /// </summary>
    private static bool TryResolveParameterValue(
        Dictionary<string, object?> parameters,
        string token,
        out object? value)
    {
        if (parameters.TryGetValue(token, out value))
            return true;

        var stripped = token.TrimStart('@', ':');
        if (parameters.TryGetValue(stripped, out value))
            return true;

        if (parameters.TryGetValue("@" + stripped, out value))
            return true;

        if (parameters.TryGetValue(":" + stripped, out value))
            return true;

        value = null;
        return false;
    }

    /// <summary>
    /// Builds the "column = value" WHERE string for a simple point-lookup plan, using the
    /// exact same parameter formatting as the legacy binder so the parser sees identical text.
    /// </summary>
    private static bool TryBuildSimpleWhereStr(
        SimpleSelectPlan simple,
        Dictionary<string, object?>? parameters,
        out string whereStr)
    {
        whereStr = string.Empty;

        // The Dictionary-based fast path is a point lookup — a full scan without WHERE
        // must fall back to the legacy parser.
        if (simple.WhereColumn is null)
            return false;

        if (simple.WhereParameter is not null)
        {
            if (parameters is null || parameters.Count == 0)
                return false;

            if (!TryResolveParameterValue(parameters, simple.WhereParameter, out var value) ||
                value is null || value == DBNull.Value)
            {
                return false;
            }

            whereStr = simple.WhereColumn + " = " + ParameterBinder.FormatParameter(value);
            return true;
        }

        if (simple.WhereLiteral is null)
            return false;

        whereStr = simple.WhereColumn + " = " + simple.WhereLiteral;
        return true;
    }

    /// <summary>
    /// Executes a simple point-lookup SELECT and returns zero-allocation <see cref="StructRow"/>
    /// results (struct enumerable — foreach on the returned value is allocation-free). Only the
    /// simple "SELECT [*|col] FROM t [WHERE col = @param|'literal'] [LIMIT n] [OFFSET m]" shape is
    /// supported; any other query shape throws <see cref="NotSupportedException"/>.
    /// </summary>
    public DataStructures.StructRowQueryEnumerable ExecuteQueryStruct(
        CachedQueryPlan plan,
        Dictionary<string, object?>? parameters = null)
    {
        if (plan.SimpleSelect is null)
        {
            var simple = SimpleSelectPlan.TryCreate(plan.Parts);
            if (simple is not null)
                plan.SimpleSelect = simple;
        }

        if (plan.SimpleSelect is not null)
        {
            // Issue #976 (E.14): the StructRow path has no ordering, so an ORDER BY plan is refused here instead of
            // answered unsorted — the same statement returned a different order through this reader than through
            // ExecuteQuery. Its contract already says an unsupported shape throws.
            if (plan.SimpleSelect.OrderByColumn is not null)
            {
                throw new NotSupportedException(
                    "ExecuteQueryStruct does not apply ORDER BY. Use ExecuteQuery for queries that sort.");
            }

            if (!this.tables.TryGetValue(plan.SimpleSelect.TableName, out var table))
            {
                return new DataStructures.StructRowQueryEnumerable(null, null, false, 0, null);
            }

            // Issue #1061: the single-file layout keeps its rows in a decoded cache rather than in record pages, so the
            // rows are materialised from the same simple WHERE condition and enumerated through the same struct shape.
            // The ITable member answers null for layouts without a cache-backed struct path.
            string? cachedWhere = null;
            if (plan.SimpleSelect.WhereColumn is not null &&
                !TryBuildSimpleWhereStr(plan.SimpleSelect, parameters, out cachedWhere))
            {
                return new DataStructures.StructRowQueryEnumerable(null, null, false, 0, null);
            }

            if (table.MaterializeStructRows(cachedWhere) is { } cachedRows)
            {
                return new DataStructures.StructRowQueryEnumerable(
                    cachedRows,
                    plan.SimpleSelect.Offset ?? 0,
                    plan.SimpleSelect.Limit);
            }

            if (table is not Table concrete)
            {
                return new DataStructures.StructRowQueryEnumerable(null, null, false, 0, null);
            }

            if (plan.SimpleSelect.WhereColumn is null)
            {
                // Full scan (no WHERE) is supported by the zero-alloc StructRow path.
                return new DataStructures.StructRowQueryEnumerable(
                    concrete, null, true, plan.SimpleSelect.Offset ?? 0, plan.SimpleSelect.Limit);
            }

            if (!TryBuildSimpleWhereStr(plan.SimpleSelect, parameters, out var built))
            {
                return new DataStructures.StructRowQueryEnumerable(null, null, false, 0, null);
            }

            return new DataStructures.StructRowQueryEnumerable(
                concrete, built, true, plan.SimpleSelect.Offset ?? 0, plan.SimpleSelect.Limit);
        }

        throw new NotSupportedException(
            "ExecuteQueryStruct supports simple point-lookup SELECTs only. Use ExecuteQuery for full SQL support.");
    }

    /// <summary>
    /// Parses SQL using the enhanced parser with full dialect support and error recovery.
    /// <para>
    /// Errors are reported, not thrown, so a caller can decide whether the understood prefix is enough. Nothing is
    /// written to the console (issue #676 item 6): diagnostics go to <see cref="SqlQueryValidator.WarningSink"/> when a
    /// host opted in. A caller that is going to <em>execute</em> the returned tree must use
    /// <see cref="ParseStrictWithEnhancedParser"/> instead — a tree built from a prefix silently drops the rest of the
    /// statement (issue #685).
    /// </para>
    /// </summary>
    /// <param name="sql">The SQL statement to parse.</param>
    /// <param name="dialect">The SQL dialect to use (defaults to SharpCoreDB).</param>
    /// <returns>The parsed AST node, or null if parsing failed.</returns>
    public static SqlNode? ParseWithEnhancedParser(string sql, ISqlDialect? dialect = null)
    {
        var parser = new EnhancedSqlParser(dialect ?? SqlDialectFactory.Default);
        var ast = parser.Parse(sql);

        if (parser.HasErrors)
        {
            // The sink is the process-wide opt-in the SQL validator already uses, so a host that wants parser
            // diagnostics has one place to wire them and a host that does not gets no output at all.
            foreach (var error in parser.Errors)
            {
                SqlQueryValidator.WarningSink?.Invoke($"SQL Parser: {error}");
            }
        }

        return ast;
    }

    /// <summary>
    /// Parses SQL and refuses anything the parser could not read in full.
    /// <para>
    /// Issue #685: the execution paths call this, because they run what the parser returns. Anything after the first
    /// unrecognised token used to be dropped and the prefix executed, which produced an empty or wrong result with no
    /// error — worse than refusing the statement, because the caller cannot tell the difference from a real answer.
    /// </para>
    /// </summary>
    /// <param name="sql">The SQL statement to parse.</param>
    /// <param name="dialect">The SQL dialect to use (defaults to SharpCoreDB).</param>
    /// <returns>The parsed AST node; never <see langword="null"/> when it returns.</returns>
    /// <exception cref="SqlSyntaxException">The statement was not read in full.</exception>
    public static SqlNode ParseStrictWithEnhancedParser(string sql, ISqlDialect? dialect = null)
    {
        var parser = new EnhancedSqlParser(dialect ?? SqlDialectFactory.Default);
        var ast = parser.Parse(sql);

        if (parser.HasErrors || ast is null)
        {
            var details = parser.Errors.Count > 0
                ? string.Join(" ", parser.Errors)
                : "the parser produced no statement";
            throw new SqlSyntaxException(
                $"Cannot parse SQL statement: {details}",
                sql,
                ExtractTrailingContent(parser.Errors));
        }

        return ast;
    }

    /// <summary>
    /// Reads the offending text back out of the parser's "Unexpected trailing content: '…'" error, so a caller can point
    /// at the token it did not understand without parsing the message again.
    /// </summary>
    /// <param name="errors">The parser errors.</param>
    /// <returns>The trailing text when one of the errors reported it, otherwise <see langword="null"/>.</returns>
    private static string? ExtractTrailingContent(IReadOnlyList<string> errors)
    {
        const string Marker = "Unexpected trailing content: '";
        foreach (var error in errors)
        {
            var start = error.IndexOf(Marker, StringComparison.Ordinal);
            if (start < 0)
            {
                continue;
            }

            start += Marker.Length;
            var end = error.LastIndexOf('\'');
            return end > start ? error[start..end] : error[start..];
        }

        return null;
    }

    /// <summary>
    /// Converts an AST node back to SQL string for debugging.
    /// </summary>
    /// <param name="node">The AST node to convert.</param>
    /// <param name="dialect">The SQL dialect to use.</param>
    /// <returns>The SQL string representation.</returns>
    public static string? AstToSql(SqlNode node, ISqlDialect? dialect = null)
    {
        var visitor = new SqlToStringVisitor(dialect ?? SqlDialectFactory.Default);
        return node.Accept(visitor)?.ToString();
    }

    /// <summary>
    /// Validates SQL syntax without executing it.
    /// </summary>
    /// <param name="sql">The SQL to validate.</param>
    /// <param name="errors">Output list of validation errors.</param>
    /// <returns>True if SQL is valid, false otherwise.</returns>
    public static bool ValidateSql(string sql, out List<string> errors)
    {
        var parser = new EnhancedSqlParser();
        var ast = parser.Parse(sql);
        errors = [.. parser.Errors];
        return ast != null && !parser.HasErrors;
    }
}
