// <copyright file="Database.Execution.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

// ✅ RELOCATED: This file was moved from root SharpCoreDB/ to Database/Execution/
// Original path: SharpCoreDB/Database.Execution.cs
// New path: SharpCoreDB/Database/Execution/Database.Execution.cs
// Date: December 2025

namespace SharpCoreDB;

using System.Runtime.CompilerServices;
using System.Text.Json;

/// <summary>
/// Database implementation - Execution partial class.
/// Handles SQL execution with modern C# 15 patterns and async support.
/// 
/// Location: Database/Execution/Database.Execution.cs
/// Purpose: SQL command execution (sync + async), query execution, compiled queries
/// Features: Group commit WAL, query plan caching, parameter validation
/// Dependencies: SqlParser, QueryPlanCache, GroupCommitWAL
/// </summary>
public partial class Database
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private SqlParser GetSharedSqlParser()
    {
        if (_sharedSqlParser is null)
        {
            // Requirement R-CW: a multi-writer database's CREATE TABLE builds MvccTables on the MVCC store; every
            // other database keeps the directory factory it has always used.
            _sharedSqlParser = ConcurrencyMode == ConcurrencyMode.MultiWriter
                ? new SqlParser(
                    tables,
                    _dbPath,
                    new SharpCoreDB.Storage.Mvcc.MvccTableFactory(MvccStore),
                    isReadOnly,
                    queryCache,
                    config)
                : new SqlParser(tables, _dbPath, storage, isReadOnly, queryCache, config);

            // Views and stored procedures are restored here rather than at open time: a handle that only reads tables
            // never creates a parser, and a read-only metadata route opens one of those per call.
            SeedPersistedCatalog(_sharedSqlParser);

            _sharedSqlParser.Database = this;
            _sharedSqlParser.HostDatabase = this;
            AttachOptionalProviders(_sharedSqlParser);
        }

        return _sharedSqlParser;
    }

    /// <summary>
    /// The shared parser for internal diagnostics and allocation probes (spec 019 T005). Internal only;
    /// this adds no public API surface.
    /// </summary>
    internal SqlParser SharedSqlParser => GetSharedSqlParser();

    /// <summary>
    /// Attaches the optional SQL extensions that live in separate assemblies and are therefore
    /// resolved from the service provider instead of being referenced directly: the GRAPH_RAG
    /// provider and the vector query optimizer.
    /// <para>
    /// The vector optimizer used to be attached nowhere at all. <c>SqlParser.VectorQueryOptimizer</c>
    /// was an <c>internal static</c> property that no code inside this assembly ever set and no other
    /// assembly could set (the type is internal), so both of its consumers were permanent no-ops:
    /// <c>CREATE VECTOR INDEX</c> built no index, and the <c>ORDER BY vec_distance_*(...) LIMIT k</c>
    /// planner branch was never entered. Resolving <see cref="IVectorQueryOptimizer"/> here — the same
    /// way the GRAPH_RAG provider is resolved — is what makes <c>AddVectorSupport()</c> reach the
    /// planner. Both lookups are cached on the database, so a parser rebuild costs nothing when the
    /// extension is registered and resolves to null only once when it is not.
    /// </para>
    /// </summary>
    /// <param name="parser">The parser instance to configure.</param>
    private void AttachOptionalProviders(SqlParser parser)
    {
        if (_cachedGraphRagProvider is null)
        {
            _cachedGraphRagProvider = _serviceProvider.GetService(typeof(IGraphRagProvider)) as IGraphRagProvider;
        }

        if (_cachedGraphRagProvider is not null)
        {
            parser.SetGraphRagProvider(_cachedGraphRagProvider);
        }

        // The optimizer this database's planner uses: the one the host installed (IDatabase.SetVectorQueryOptimizer) or
        // the registered singleton scoped to this database (issue #1056 finding 3). Resolving it through the same
        // property the artifact pass reads keeps the parser and the persisted graphs on one optimizer — the unscoped
        // singleton used to be attached here, so two databases opened in one process shared an index registry.
        if (this.VectorOptimizer is { } vectorOptimizer)
        {
            parser.SetVectorQueryOptimizer(vectorOptimizer);
        }

        // The parser builds an index; this database persists it, so it needs to hear about the build to know which rows the
        // graph describes (see Database.VectorArtifacts).
        parser.VectorIndexBuiltCallback = this.OnVectorIndexBuilt;
    }


    /// <summary>
    /// The prologue the four <c>ExecuteSQL</c> entry points share. It reads a comment as whitespace
    /// (<see cref="SqlComments"/>), and runs a transaction statement or a MERGE, neither of which is a parser shape.
    /// </summary>
    /// <param name="sql">The statement; on return, the statement without comments.</param>
    /// <param name="written">The statement as written, which the validator reads.</param>
    /// <returns><see langword="true"/> when nothing is left for the caller to run.</returns>
    private bool TryExecuteOutsideParser(ref string sql, out string written)
    {
        written = sql;
        sql = SqlStatementText.Normalize(sql);

        // MERGE INTO … USING … ON … WHEN [NOT] MATCHED THEN … (ANSI SQL item D7) runs through its own reader on both
        // layouts.
        return sql.Length == 0
            || SqlTransactionStatement.TryExecute(sql, this)
            || SqlMergeStatement.TryExecute(sql, this)
            || (SharpCoreDB.Services.DialectContext.Effective(config?.SqlDialect ?? SqlDialectKind.Native) == SqlDialectKind.TSql &&
                GetSharedSqlParser().TryExecuteTsqlDeclaration(sql, wal: null));
    }


    /// <summary>
    /// Returns the first whitespace-delimited token of a SQL statement as a span
    /// without allocating — replaces the hot-path <c>Trim().Split(' ')[0]</c> verb
    /// dispatch (which allocated a Trim substring, a string[] and one string per
    /// token on every ExecuteSQL/ExecuteNonQuery call). Matches Trim() semantics:
    /// leading whitespace is skipped, then the token runs until the next whitespace.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<char> FirstToken(ReadOnlySpan<char> sql)
    {
        int i = 0;
        while (i < sql.Length && char.IsWhiteSpace(sql[i]))
        {
            i++;
        }

        int start = i;
        while (i < sql.Length && !char.IsWhiteSpace(sql[i]))
        {
            i++;
        }

        return sql[start..i];
    }

    /// <summary>
    /// Increments the statement-mix event counter for <paramref name="sql"/>'s first keyword, when a
    /// listener is attached. Zero-cost otherwise: <see cref="System.Diagnostics.Tracing.EventSource.IsEnabled()"/>
    /// returns false with no dotnet-counters attached, and the keyword is read as a span (no allocation).
    /// </summary>
    /// <param name="sql">The statement being executed.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CountStatement(string sql)
    {
        if (!SharpCoreDB.Diagnostics.DatabaseEventSource.Log.IsEnabled())
        {
            return;
        }

        ReadOnlySpan<char> token = FirstToken(sql);
        if (token.Equals(SqlConstants.SELECT.AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            SharpCoreDB.Diagnostics.DatabaseEventSource.Log.IncrementSelect();
        }
        else if (token.Equals(SqlConstants.INSERT.AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            SharpCoreDB.Diagnostics.DatabaseEventSource.Log.IncrementInsert();
        }
        else if (token.Equals(SqlConstants.UPDATE.AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            SharpCoreDB.Diagnostics.DatabaseEventSource.Log.IncrementUpdate();
        }
        else if (token.Equals(SqlConstants.DELETE.AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            SharpCoreDB.Diagnostics.DatabaseEventSource.Log.IncrementDelete();
        }
    }

    /// <inheritdoc />
    public void ExecuteSQL(string sql)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        CountStatement(sql);
        using var mvccScope = EnterMvccBatchScope();   // issue #927: statements join the open MVCC transaction

        if (SharpCoreDB.Services.DialectContext.Effective(config?.SqlDialect ?? SqlDialectKind.Native) == SqlDialectKind.TSql && TsqlBatchSplitter.TrySplit(sql, out var batches))
        {
            foreach (var batch in batches)
            {
                ExecuteSQL(batch);
            }

            return;
        }

        if (TryExecuteOutsideParser(ref sql, out var written))
        {
            return;
        }

        // §2 instrumentation (2026-09-15): on the standalone-statement shape the storage write measures 0.8 µs
        // and the WAL 0.02 µs, so ~75 % of a warm ~60 µs/statement is unattributed and lives in the statement
        // machinery below the table. This is one of the two phases that had no stamp at all.
        long statementValidateStart = SharpCoreDB.Diagnostics.WritePathProfiler.Stamp();
        SqlQueryValidator.ValidateQuery(
            written, 
            null, 
            config?.SqlValidationMode ?? SqlQueryValidator.ValidationMode.Lenient,
            config?.StrictParameterValidation ?? true);
        SharpCoreDB.Diagnostics.WritePathProfiler.Add(
            SharpCoreDB.Diagnostics.WritePathProfiler.Stage.StatementValidate, statementValidateStart);

        if (FirstToken(sql).Equals(SqlConstants.SELECT.AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            // ✅ CRITICAL FIX: Flush dirty data BEFORE SELECT
            // This ensures SELECT sees all uncommitted inserts/updates/deletes
            // Without this, SELECTs run against stale in-memory state
            if (_metadataDirty || _batchUpdateActive)
            {
                Flush();
            }
            
            ExecuteSelectQuery(sql, null);
            return;
        }

        // ⚠️ REMOVED (2026-09-15): this block warmed the plan cache for DML
        // (`GetOrAddPlan(sql, null, SqlCommandType.INSERT/UPDATE/DELETE)`) and was pure waste on this path. Two
        // facts, both verified rather than assumed:
        //   * the return value is DISCARDED here, and nothing anywhere reads a DML plan entry — `CachedPlan` is
        //     consumed in exactly two places (`Database.Core.cs:939`, the struct-query path, and `ExecuteQuery`
        //     below), both SELECT paths, and the only reader, `TryGetCachedPlan`, has no callers at all;
        //   * the key is built from the normalized SQL *including literal values* (`GetNormalizedSql` collapses
        //     whitespace only), so statements that differ just in their literals — a benchmark of 20,000 distinct
        //     INSERTs, or any application that inlines values — miss every time regardless.
        // So every statement paid a normalized copy, a cache key, a `Split` of the whole statement, a
        // `CachedQueryPlan`, a cache insert and `DateTime.UtcNow` for a plan nothing reads, while the cache
        // accumulated one unusable entry per distinct statement. Measured at **~21 µs of a warm
        // 59.64 µs statement** (`--multirowinsert`, 1 row/statement, median of 5), attributed by the write-path
        // profiler as `parse`. The statement classification that fed it is gone with it — it had no other use.
        // The SELECT path keeps its cache, which is consumed and does hit (`Database.Core.cs:934`). Making DML
        // plans *useful* would be a feature, not this change: the DML path would have to accept a plan argument,
        // because `sqlParser.Execute(sql, …)` takes raw SQL.

        // ✅ UNIFIED: Use IStorageEngine for all DML operations
        // StorageEngine handles WAL, transactions, and batching consistently
        // No more separate GroupCommitWAL logic - it's integrated into the engine
        // §2 instrumentation (2026-09-15): outer stamp for the last unattributed bucket on this shape — lock
        // acquisition, the shared-parser fetch and the hand-off. `parse` nests inside, so the delta is the cost.
        long dispatchStart = SharpCoreDB.Diagnostics.WritePathProfiler.Stamp();
        lock (_walLock)
        {
            var sqlParser = GetSharedSqlParser();
            sqlParser.Execute(sql, null);
            SharpCoreDB.Diagnostics.WritePathProfiler.Add(
                SharpCoreDB.Diagnostics.WritePathProfiler.Stage.Dispatch, dispatchStart);
            
            if (!isReadOnly && IsSchemaChangingCommand(sql))
            {
                _schemaDirty = true;
                ForceSave();
                ApplyColumnarCompactionThresholdToTables();
            }
            else if (!isReadOnly)
            {
                _metadataDirty = true;
            }
        }
    }

    /// <summary>
    /// Executes a parameterized SQL command.
    /// </summary>
    /// <param name="sql">The SQL command with parameter placeholders.</param>
    /// <param name="parameters">The parameters to bind.</param>
    public void ExecuteSQL(string sql, Dictionary<string, object?> parameters)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        ArgumentNullException.ThrowIfNull(parameters);
        CountStatement(sql);
        using var mvccScope = EnterMvccBatchScope();   // issue #927: statements join the open MVCC transaction

        if (SharpCoreDB.Services.DialectContext.Effective(config?.SqlDialect ?? SqlDialectKind.Native) == SqlDialectKind.TSql && TsqlBatchSplitter.TrySplit(sql, out var batches))
        {
            foreach (var batch in batches)
            {
                ExecuteSQL(batch, parameters);
            }

            return;
        }

        if (TryExecuteOutsideParser(ref sql, out var written))
        {
            return;
        }

        // §5.5 instrumentation (2026-09-27, session 72): this overload and the two async siblings share the
        // single-argument shape but carried no stamp, so a caller that binds parameters paid a per-statement
        // cost no column showed. Same two stages, same nesting as ExecuteSQL(string) -- comparable shapes.
        long statementValidateStart = SharpCoreDB.Diagnostics.WritePathProfiler.Stamp();
        SqlQueryValidator.ValidateQuery(
            written, 
            parameters, 
            config?.SqlValidationMode ?? SqlQueryValidator.ValidationMode.Lenient,
            config?.StrictParameterValidation ?? true);
        SharpCoreDB.Diagnostics.WritePathProfiler.Add(
            SharpCoreDB.Diagnostics.WritePathProfiler.Stage.StatementValidate, statementValidateStart);

        if (FirstToken(sql).Equals(SqlConstants.SELECT.AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            // ✅ CRITICAL FIX: Flush dirty data BEFORE SELECT
            // This ensures SELECT sees all uncommitted inserts/updates/deletes
            // Without this, SELECTs run against stale in-memory state
            if (_metadataDirty || _batchUpdateActive)
            {
                Flush();
            }
            
            ExecuteSelectQuery(sql, parameters);
            return;
        }

        // ⚠️ REMOVED (2026-09-15): the identical dead plan-cache warm-up for DML — same discarded return, same
        // absence of any reader of DML plan entries (full reasoning in the non-parameterized overload above).
        // Repeated parameterized DML would have hit this cache, but nothing reads the entries, so the whole
        // chain was cost without effect.

        // ✅ UNIFIED: Use IStorageEngine for all DML operations
        // StorageEngine handles WAL, transactions, and batching consistently
        // No more separate GroupCommitWAL logic - it's integrated into the engine
        long dispatchStart = SharpCoreDB.Diagnostics.WritePathProfiler.Stamp();
        lock (_walLock)
        {
            var sqlParser = GetSharedSqlParser();
            sqlParser.Execute(sql, parameters, null);
            SharpCoreDB.Diagnostics.WritePathProfiler.Add(
                SharpCoreDB.Diagnostics.WritePathProfiler.Stage.Dispatch, dispatchStart);
            
            if (!isReadOnly && IsSchemaChangingCommand(sql))
            {
                _schemaDirty = true;
                ForceSave();
                ApplyColumnarCompactionThresholdToTables();
            }
            else if (!isReadOnly)
            {
                _metadataDirty = true;
            }
        }
    }

    /// <summary>
    /// Executes a parameterized SQL command with positional parameters.
    /// </summary>
    /// <param name="sql">The SQL statement with ? placeholders.</param>
    /// <param name="parameters">Parameters in order of ? placeholders.</param>
    public void ExecuteSQL(string sql, params object?[] parameters)
    {
        if (parameters is null || parameters.Length == 0)
        {
            ExecuteSQL(sql);
            return;
        }

        Dictionary<string, object?> paramDict = [];  // ✅ C# 15: Collection expression
        for (int i = 0; i < parameters.Length; i++)
        {
            paramDict[$"@p{i}"] = parameters[i];
        }

        ExecuteSQL(sql, paramDict);
    }

    /// <inheritdoc />
    public async Task ExecuteSQLAsync(string sql, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        CountStatement(sql);
        using var mvccScope = EnterMvccBatchScope();   // issue #927: statements join the open MVCC transaction

        if (SharpCoreDB.Services.DialectContext.Effective(config?.SqlDialect ?? SqlDialectKind.Native) == SqlDialectKind.TSql && TsqlBatchSplitter.TrySplit(sql, out var batches))
        {
            foreach (var batch in batches)
            {
                await ExecuteSQLAsync(batch, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        if (TryExecuteOutsideParser(ref sql, out var written))
        {
            return;
        }

        // §5.5 (ii) follow-up (2026-09-27, session 75): the sync sibling has validated its statement since
        // 2026-09-15 and this overload never called the validator at all — so a caller that reached the
        // database asynchronously (ADO.NET async, EF Core, the Serilog sink) bypassed a security check its
        // own sync twin enforced, and the two disagreed about which SQL is acceptable. Same call, same
        // arguments, same position as `ExecuteSQL(string)`: before the SELECT branch, so the entry points
        // stay comparable column for column.
        long statementValidateStart = SharpCoreDB.Diagnostics.WritePathProfiler.Stamp();
        SqlQueryValidator.ValidateQuery(
            written,
            null,
            config?.SqlValidationMode ?? SqlQueryValidator.ValidationMode.Lenient,
            config?.StrictParameterValidation ?? true);
        SharpCoreDB.Diagnostics.WritePathProfiler.Add(
            SharpCoreDB.Diagnostics.WritePathProfiler.Stage.StatementValidate, statementValidateStart);

        if (FirstToken(sql).Equals(SqlConstants.SELECT.AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            await ExecuteSelectQueryAsync(sql, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        // ⚠️ REMOVED (2026-09-24): the DML plan-cache warming was still here, and it is the same block that was
        // removed from `ExecuteSQL(string)` on 2026-09-15 as measured pure waste — see the full note in that
        // method. The 2026-09-15 sweep missed this overload and the parameterized async one below because it
        // only touched the single-argument entry point. The return value is discarded, nothing reads a DML plan
        // entry (`TryGetCachedPlan` has no callers at all; `CachedPlan` is consumed only on the two SELECT
        // paths), and the key includes literal values, so a caller using distinct literals missed every time.
        // Every such statement paid a normalised copy, a cache key, a `Split` of the whole statement, a
        // `CachedQueryPlan`, a cache insert and `DateTime.UtcNow` for a plan nothing reads — measured at ~21 µs
        // of a warm ~60 µs statement on the sibling path.

        // ✅ UNIFIED: Use IStorageEngine for all DML operations
        // StorageEngine handles WAL, transactions, and batching consistently
        // No more separate GroupCommitWAL logic - it's integrated into the engine
        // §5.5 instrumentation (2026-09-27): the async twin of ExecuteSQL(string) — both of its stages now,
        // `stmt-validate` (added 2026-09-27, session 75) and this Dispatch envelope.
        long dispatchStart = SharpCoreDB.Diagnostics.WritePathProfiler.Stamp();
        lock (_walLock)
        {
            var sqlParser = GetSharedSqlParser();
            sqlParser.Execute(sql, null);
            SharpCoreDB.Diagnostics.WritePathProfiler.Add(
                SharpCoreDB.Diagnostics.WritePathProfiler.Stage.Dispatch, dispatchStart);
            
            if (!isReadOnly && IsSchemaChangingCommand(sql))
            {
                _schemaDirty = true;
                ForceSave();
                ApplyColumnarCompactionThresholdToTables();
            }
            else if (!isReadOnly)
            {
                _metadataDirty = true;
            }
        }
    }

    /// <summary>
    /// Executes a parameterized SQL command asynchronously.
    /// </summary>
    /// <param name="sql">The SQL command with parameter placeholders.</param>
    /// <param name="parameters">The parameters to bind.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public async Task ExecuteSQLAsync(string sql, Dictionary<string, object?> parameters, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        ArgumentNullException.ThrowIfNull(parameters);
        CountStatement(sql);
        using var mvccScope = EnterMvccBatchScope();   // issue #927: statements join the open MVCC transaction

        if (SharpCoreDB.Services.DialectContext.Effective(config?.SqlDialect ?? SqlDialectKind.Native) == SqlDialectKind.TSql && TsqlBatchSplitter.TrySplit(sql, out var batches))
        {
            foreach (var batch in batches)
            {
                await ExecuteSQLAsync(batch, parameters, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        if (TryExecuteOutsideParser(ref sql, out var written))
        {
            return;
        }

        // §5.5 (ii) follow-up (2026-09-27, session 75): the parameterized sync sibling validates the
        // statement *and* the parameter set (`StrictParameterValidation`); this overload did neither, so the
        // async entry point ADO.NET-shaped callers reach accepted a statement whose named parameters do not
        // match the SQL where the sync one threw. Same call, same arguments, same position as
        // `ExecuteSQL(sql, parameters)`.
        long statementValidateStart = SharpCoreDB.Diagnostics.WritePathProfiler.Stamp();
        SqlQueryValidator.ValidateQuery(
            written,
            parameters,
            config?.SqlValidationMode ?? SqlQueryValidator.ValidationMode.Lenient,
            config?.StrictParameterValidation ?? true);
        SharpCoreDB.Diagnostics.WritePathProfiler.Add(
            SharpCoreDB.Diagnostics.WritePathProfiler.Stage.StatementValidate, statementValidateStart);

        if (FirstToken(sql).Equals(SqlConstants.SELECT.AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            await ExecuteSelectQueryAsync(sql, parameters, cancellationToken).ConfigureAwait(false);
            return;
        }

        // ⚠️ REMOVED (2026-09-24): same block, same verdict — see the note in `ExecuteSQL(string)`. This is the
        // parameterized *async* entry point, which is what ADO.NET-style callers reach, so the waste was not
        // only on an unused corner: it sat directly on a user-facing path. Nothing reads a DML plan entry, and
        // the cache key includes parameter names *and* the literal-bearing SQL, so distinct calls still missed.

        // ✅ UNIFIED: Use IStorageEngine for all DML operations
        // StorageEngine handles WAL, transactions, and batching consistently
        // No more separate GroupCommitWAL logic - it's integrated into the engine
        // §5.5 instrumentation (2026-09-27): the parameterized async entry point ADO.NET-shaped callers
        // reach. It carries `stmt-validate` too since session 75, like its sync sibling.
        long dispatchStart = SharpCoreDB.Diagnostics.WritePathProfiler.Stamp();
        lock (_walLock)
        {
            var sqlParser = GetSharedSqlParser();
            sqlParser.Execute(sql, parameters, null);
            SharpCoreDB.Diagnostics.WritePathProfiler.Add(
                SharpCoreDB.Diagnostics.WritePathProfiler.Stage.Dispatch, dispatchStart);
            
            if (!isReadOnly && IsSchemaChangingCommand(sql))
            {
                _schemaDirty = true;
                ForceSave();
                ApplyColumnarCompactionThresholdToTables();
            }
            else if (!isReadOnly)
            {
                _metadataDirty = true;
            }
        }
    }

    /// <summary>
    /// Executes SELECT query with plan caching.
    /// </summary>
    private void ExecuteSelectQuery(string sql, Dictionary<string, object?>? parameters)
    {
        var sqlParser = GetSharedSqlParser();
        sqlParser.Execute(sql, parameters ?? new Dictionary<string, object?>());
    }

    /// <summary>
    /// Executes SELECT query asynchronously with plan caching.
    /// </summary>
    private async Task ExecuteSelectQueryAsync(string sql, Dictionary<string, object?>? parameters, CancellationToken cancellationToken)
    {
        await Task.Run(() =>
        {
            var sqlParser = GetSharedSqlParser();
            sqlParser.Execute(sql, parameters ?? new Dictionary<string, object?>());
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Executes a query and returns the results.
    /// </summary>
    /// <param name="sql">The SQL query.</param>
    /// <param name="parameters">Optional query parameters.</param>
    /// <returns>The query results.</returns>
    public List<Dictionary<string, object>> ExecuteQuery(string sql, Dictionary<string, object?>? parameters = null)
    {
        // A comment is whitespace (SqlComments); a statement that is nothing but comments returns no rows.
        sql = SqlStatementText.Normalize(sql);
        if (sql is { Length: 0 })
        {
            return [];
        }

        CountStatement(sql);
        using var mvccScope = EnterMvccBatchScope();   // issue #927: reads join the open MVCC transaction (read-your-writes)

        // ✅ FIX (Known Issue 4): Flush pending BATCH (ITable bulk/transaction) writes before
        // executing the query so they are visible without an explicit database.Flush().
        // NOTE: We deliberately do NOT flush on plain _metadataDirty — SQL INSERTs are already
        // visible in-memory on the default engine, and a blanket metadata flush here breaks
        // read-after-write for the page-based engine (regression observed in the full suite).
        if (_batchUpdateActive)
        {
            Flush();
        }

        var entry = GetOrAddPlan(sql, parameters, SqlCommandType.SELECT);
        var sqlParser = GetSharedSqlParser();
        if (entry is not null)
            return sqlParser.ExecuteQuery(entry.CachedPlan, parameters);
        return sqlParser.ExecuteQuery(sql, parameters);
    }

    /// <summary>
    /// Executes a query with optional encryption bypass.
    /// </summary>
    /// <param name="sql">The SQL query.</param>
    /// <param name="parameters">Optional query parameters.</param>
    /// <param name="noEncrypt">If true, bypasses encryption for this query.</param>
    /// <returns>The query results.</returns>
    public List<Dictionary<string, object>> ExecuteQuery(string sql, Dictionary<string, object?>? parameters, bool noEncrypt)
    {
        // A comment is whitespace (SqlComments); a statement that is nothing but comments returns no rows.
        sql = SqlStatementText.Normalize(sql);
        if (sql is { Length: 0 })
        {
            return [];
        }

        CountStatement(sql);
        using var mvccScope = EnterMvccBatchScope();   // issue #927: reads join the open MVCC transaction (read-your-writes)

        // ✅ FIX (Known Issue 4): Flush pending BATCH writes so they are visible without an
        // explicit database.Flush() (see the parameterless overload for the _metadataDirty note).
        if (_batchUpdateActive)
        {
            Flush();
        }

        var sqlParser = GetSharedSqlParser();
        return sqlParser.ExecuteQuery(sql, parameters ?? [], noEncrypt);
    }

    /// <summary>
    /// Executes a compiled query plan (zero parsing overhead).
    /// Expected: 5-10x faster than ExecuteQuery for repeated queries.
    /// </summary>
    /// <param name="plan">The compiled query plan.</param>
    /// <param name="parameters">Optional query parameters.</param>
    /// <returns>The query results.</returns>
    public List<Dictionary<string, object>> ExecuteCompiled(CompiledQueryPlan plan, Dictionary<string, object?>? parameters = null)
    {
        using var mvccScope = EnterMvccBatchScope();   // issue #927
        var cached = new CachedQueryPlan(plan.Sql, SqlLiteralScanner.SplitStatement(plan.Sql));
        var sqlParser = GetSharedSqlParser();
        return sqlParser.ExecuteQuery(cached, parameters);
    }

    /// <summary>
    /// Executes a prepared statement with compiled query optimization.
    /// ✅ PERFORMANCE FIX: Use CompiledQueryExecutor for compiled plans, fallback to SqlParser.
    /// This provides true zero-parsing execution for compiled queries.
    /// Reduces execution time from ~12,793ms to ~8ms for 1000 compiled queries (1600x faster).
    /// </summary>
    /// <param name="stmt">The prepared statement.</param>
    /// <param name="parameters">Optional query parameters.</param>
    /// <returns>The query results.</returns>
    public List<Dictionary<string, object>> ExecuteCompiledQuery(DataStructures.PreparedStatement stmt, Dictionary<string, object?>? parameters = null)
    {
        ArgumentNullException.ThrowIfNull(stmt);
        
        // ✅ CRITICAL FIX: Flush dirty data BEFORE executing compiled query
        // This ensures the compiled query executor sees all uncommitted inserts/updates/deletes
        // Without this, ExecuteCompiledQuery reads stale in-memory state (the "141/200 mystery")
        // NOTE: If this flush causes performance regression in compiled queries, investigate
        // optimizing the flush mechanism or caching table state differently. The flush is
        // necessary because ExecuteSQL writes to storage but in-memory tables may be stale.
        // See Database.Execution.cs ExecuteSQL() SELECT path for the same pattern.
        if (_metadataDirty || _batchUpdateActive)
        {
            Flush();
        }
        
        // ✅ Use CompiledQueryExecutor if available for maximum performance — but only when the plan takes no
        // parameters. CompiledQueryExecutor.Execute ignores its parameters argument: it filters with the delegate the
        // plan compiled, which tests the parameter's NAME as a column, so a parameterised compiled query answered zero
        // rows in directory mode (measured 2026-12-15: `Prepare("SELECT id FROM t WHERE id = @id")` +
        // `ExecuteCompiledQuery(stmt, { id = 1 })` on a table holding id 1 → 0 rows, while the single-file path
        // answered the row). A plan with parameters runs through the parser on its own SQL text with the dictionary,
        // which is what DatabaseExtensions.ExecuteCompiledQuery already does for the single-file layout.
        if (stmt.CompiledPlan is not null &&
            (parameters is null || parameters.Count == 0) &&
            stmt.CompiledPlan.ParameterNames.Count == 0)
        {
            var executor = new Services.CompiledQueryExecutor(tables);
            return executor.Execute(stmt.CompiledPlan);
        }

        if (stmt.CompiledPlan is not null)
        {
            return ExecuteCompiled(stmt.CompiledPlan, parameters);
        }
        
        // ✅ Fallback: the shared parser created by GetSharedSqlParser() (which also attaches the
        // optional GRAPH_RAG provider and vector optimizer). This block used to build its own
        // SqlParser, so a compiled query falling back here got a parser without either extension —
        // the second of the two creation sites is exactly how an extension point loses its wiring.
        return GetSharedSqlParser().ExecuteQuery(stmt.Plan, parameters);
    }

    /// <inheritdoc />
    public Dictionary<string, object>? FindByPrimaryKey(string tableName, object key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(key);

        if (!tables.TryGetValue(tableName, out var table))
            return null;

        return table.FindByPrimaryKey(key);
    }

    /// <inheritdoc />
    public List<Dictionary<string, object>> FindByIndex(string tableName, string column, object value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentException.ThrowIfNullOrWhiteSpace(column);
        ArgumentNullException.ThrowIfNull(value);

        if (!tables.TryGetValue(tableName, out var table))
            return [];

        return table.FindByIndex(column, value);
    }

    /// <inheritdoc />
    public bool UpdateByPrimaryKey(string tableName, object key, Dictionary<string, object> updates)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(updates);

        if (!tables.TryGetValue(tableName, out var table))
            return false;

        lock (_walLock)
        {
            bool result = table.UpdateByPrimaryKey(key, updates);
            if (result && !isReadOnly)
            {
                _metadataDirty = true;
            }

            return result;
        }
    }

    /// <inheritdoc />
    public bool DeleteByPrimaryKey(string tableName, object key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(key);

        if (!tables.TryGetValue(tableName, out var table))
            return false;

        lock (_walLock)
        {
            bool result = table.DeleteByPrimaryKey(key);
            if (result && !isReadOnly)
            {
                _metadataDirty = true;
            }

            return result;
        }
    }

    /// <summary>
    /// Applies the configured columnar auto-compaction threshold to all tables.
    /// Called after schema changes to ensure new tables have correct settings.
    /// </summary>
    private void ApplyColumnarCompactionThresholdToTables()
    {
        if (this.config is null)
            return;

        var threshold = this.config.ColumnarAutoCompactionThreshold;
        foreach (var table in tables.Values)
        {
            if (table is Table concrete)
            {
                concrete.SetCompactionThreshold(threshold);
            }
        }
    }

    /// <summary>
    /// Flushes pending data to disk synchronously.
    /// ✅ UNIFIED: Uses the storage engine's flush mechanism instead of GroupCommitWAL
    /// Used for testing and explicit durability control.
    /// </summary>
    public void FlushPendingWalStatements()
    {
        // ✅ Delegate to unified storage engine flush
        Flush();
    }
}
