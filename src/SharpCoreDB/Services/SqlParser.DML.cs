// <copyright file="SqlParser.DML.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using SharpCoreDB.Constants;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Execution;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Storage.Hybrid;
using System.Buffers;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

/// <summary>
/// SqlParser partial class containing DML (Data Manipulation Language) operations:
/// INSERT, UPDATE, DELETE, SELECT, EXPLAIN.
/// </summary>
public partial class SqlParser
{
    /// <summary>The <c>NATURAL</c> join keyword.</summary>
    private const string NaturalKeyword = "NATURAL";

    /// <summary>The <c>USING</c> join keyword.</summary>
    private const string UsingKeyword = "USING";

    private const string UpdateKeyword = "UPDATE";
    private const string DeleteKeyword = "DELETE";
    private const string SelectKeyword = "SELECT";
    private const string RightKeyword = "RIGHT";
    private const string InnerKeyword = "INNER";
    private const string CrossKeyword = "CROSS";
    private const string DistinctKeyword = "DISTINCT";
    private const string HavingKeyword = "HAVING";
    private const string GroupKeyword = "GROUP";
    private const string WhereKeyword = "WHERE";
    private const string OrderKeyword = "ORDER";
    private const string IsTrueKeyword = "IS TRUE";
    private const string IsNotTrueKeyword = "IS NOT TRUE";
    private const string IsFalseKeyword = "IS FALSE";
    private const string IsNotFalseKeyword = "IS NOT FALSE";
    private const string IsUnknownKeyword = "IS UNKNOWN";
    private const string IsNotUnknownKeyword = "IS NOT UNKNOWN";

    // The target of an UPDATE and of a DELETE — the table, an optional row alias and the clause that follows — is read
    // by SqlDmlTarget (issue #908). The two regexes that used to live here read the table name and then an optional
    // clause with no end anchor, so `DELETE FROM t AS a WHERE a.id = 1` matched the table, did not match the optional
    // WHERE, and ran as "delete every row"; `UPDATE t AS a SET …` was refused. The WHERE clause is OPTIONAL in both
    // statements, as SQLite reads it (2026-09-27, session 73), and the SET list and the WHERE clause are split by
    // SplitUpdateSetAndWhere at the first WHERE outside a quoted literal or parentheses.

    /// <summary>
    /// v2: Pre-compiled regex used to detect subqueries in SELECT routing.
    /// Previously a per-query Regex cache lookup/creation was incurred.
    /// </summary>
    private static readonly Regex SubqueryStartRegex = new(
        @"\(\s*SELECT\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// A trailing <c>OFFSET n</c> whose statement carries no LIMIT. SQLite rejects that statement
    /// (<c>near "OFFSET": syntax error</c>); this engine used to ignore the OFFSET and return the first page,
    /// which is worse than an error because a client could believe it received page 2 (issue #546).
    /// </summary>
    private static bool IsParenthesizedQuery(string sql)
    {
        var span = sql.AsSpan().TrimStart();
        return span.Length > 0 && span[0] == '(';
    }

    private static readonly Regex OffsetWithoutLimitRegex = new(
        @"\bOFFSET\s+[+-]?\d+\s*;?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// Detects actual SQL parameters (@p0, :param, ?) excluding @ symbols inside string literals.
    /// CRITICAL: Prevents false positives from email addresses like 'test@example.com'.
    /// Handles both single quotes and escaped quotes ('') inside string literals.
    /// </summary>
    private static bool HasActualParameters(string sql)
    {
        bool inString = false;
        char stringChar = '\0';

        for (int i = 0; i < sql.Length; i++)
        {
            char c = sql[i];

            // Track string literal boundaries (including escaped quotes '' or "")
            if (c == '\'' || c == '"')
            {
                if (!inString)
                {
                    inString = true;
                    stringChar = c;
                }
                else if (c == stringChar)
                {
                    // Check for doubled quotes ('' or "") which is SQL escape syntax
                    if (i + 1 < sql.Length && sql[i + 1] == stringChar)
                    {
                        i++; // Skip the second quote
                        continue;
                    }
                    inString = false;
                }
            }

            // Check for parameter markers ONLY OUTSIDE string literals
            if (!inString)
            {
                // @p0, @param style (used by EF Core)
                if (c == '@' && i + 1 < sql.Length && char.IsLetterOrDigit(sql[i + 1]))
                    return true;

                // :param style (used by some providers)
                if (c == ':' && i + 1 < sql.Length && char.IsLetterOrDigit(sql[i + 1]))
                    return true;

                // ? style (positional parameters)
                if (c == '?')
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// <c>x IN name</c> is <c>x IN (SELECT * FROM name)</c>, as in SQLite: written so, and the statement split again,
    /// for every reader after it.
    /// </summary>
    private static void RewriteInTable(ref string sql, ref string[] parts)
    {
        var rewritten = SqlInTableRewriter.Rewrite(sql);
        if (!ReferenceEquals(rewritten, sql))
        {
            sql = rewritten;
            parts = SqlLiteralScanner.SplitStatement(sql);
        }
    }

    /// <summary>
    /// A quoted function name (<c>"COUNT"(*)</c>, <c>[upper](name)</c>) is a call, as in SQLite: written bare, and the
    /// statement split again, for every reader after it.
    /// </summary>
    private static void UnquoteFunctionNames(ref string sql, ref string[] parts)
    {
        var unquoted = SqlFunctionNames.UnquoteFunctionNames(sql);
        if (!ReferenceEquals(unquoted, sql))
        {
            sql = unquoted;
            parts = SqlLiteralScanner.SplitStatement(sql);
        }
    }

    /// <summary>
    /// A statement with a WITH clause, parsed in full: a query runs through <see cref="AstExecutor.ExecuteWith"/>; an
    /// INSERT, UPDATE or DELETE that follows the clause (as SQLite allows) runs through its usual handler with the CTEs in
    /// scope.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="noEncrypt">If true, bypasses encryption for this statement.</param>
    /// <param name="wal">The write-ahead log, when the caller keeps one.</param>
    /// <returns>The query's rows, or the RETURNING rows an INSERT, UPDATE or DELETE produces; otherwise an empty list.</returns>
    private List<Dictionary<string, object>> ExecuteWithStatement(string sql, bool noEncrypt, IWAL? wal = null)
    {
        SqlNode? parsed = null;
        SqlSyntaxException? parseError = null;
        try
        {
            parsed = ParseStrictWithEnhancedParser(sql);
        }
        catch (SqlSyntaxException ex)
        {
            parseError = ex;
        }

        if (parsed is WithNode { OuterQuery: InsertNode or UpdateNode or DeleteNode } withDml)
        {
            int dmlStart = FirstTopLevelKeyword(sql, withDml.OuterQuery.Position, "INSERT", UpdateKeyword, DeleteKeyword);
            if (dmlStart < 0)
            {
                throw new SqlSyntaxException(
                    $"Cannot parse SQL statement: expected the statement after WITH: {sql}", sql);
            }

            return ExecuteWithDml(sql, withDml, sql[dmlStart..], noEncrypt, wal);
        }

        if (parsed is WithNode with)
        {
            return new AstExecutor(this.tables, noEncrypt) { ReadsHiddenColumns = _readsHiddenColumns }.ExecuteWith(with);
        }

        if (parseError is null)
        {
            throw new SqlSyntaxException($"Cannot parse SQL statement: expected a query after WITH: {sql}", sql);
        }

        // An INSERT, UPDATE or DELETE after the WITH clause whose full statement the parser could not read (an INSERT
        // whose source is itself a WITH, for one): the CTE prefix is parsed on its own and the DML runs through its usual
        // handler with the CTEs in the executor's scope.
        int dmlKeyword = FirstTopLevelKeyword(sql, 0, "INSERT", UpdateKeyword, DeleteKeyword);
        if (dmlKeyword < 0 ||
            ParseStrictWithEnhancedParser(sql[..dmlKeyword].TrimEnd() + " SELECT 1") is not WithNode withPrefix)
        {
            throw parseError;
        }

        return ExecuteWithDml(sql, withPrefix, sql[dmlKeyword..], noEncrypt, wal);
    }

    /// <summary>
    /// Executes the INSERT, UPDATE or DELETE that follows a WITH clause with the clause's common table expressions in
    /// scope, as SQLite does: a CTE is read by name before a table of the same name, and every match and value is computed
    /// before the first write, so a subquery over the table being changed reads it as it was.
    /// </summary>
    /// <param name="sql">The whole statement, for error messages.</param>
    /// <param name="with">The WITH clause with its common table expressions.</param>
    /// <param name="dmlSql">The INSERT, UPDATE or DELETE text.</param>
    /// <param name="noEncrypt">If true, bypasses encryption for this statement.</param>
    /// <param name="wal">The write-ahead log, when the caller keeps one.</param>
    /// <returns>The RETURNING rows, when the statement has a RETURNING clause; otherwise an empty list.</returns>
    private List<Dictionary<string, object>> ExecuteWithDml(
        string sql, WithNode with, string dmlSql, bool noEncrypt, IWAL? wal)
    {
        var executor = new AstExecutor(this.tables, noEncrypt) { ReadsHiddenColumns = _readsHiddenColumns, ReadOncePerStatement = true };
        executor.EvaluateCommonTableExpressions(with);

        var parts = SqlLiteralScanner.SplitStatement(dmlSql);
        if (parts.Length == 0)
        {
            throw new SqlSyntaxException($"Cannot parse SQL statement: expected a statement after WITH: {sql}", sql);
        }

        var first = parts[0].TrimEnd(';');
        var second = parts.Length > 1 ? parts[1] : string.Empty;
        _pendingQueryResults = [];
        if (TryReadInsertConflictPolicy(dmlSql, parts, out var conflictSql, out var conflictPolicy))
        {
            ExecuteInsert(conflictSql, wal, executor, conflictPolicy);
        }
        else if (first.Equals(SqlConstants.INSERT, StringComparison.OrdinalIgnoreCase) &&
            second.Equals(SqlConstants.INTO, StringComparison.OrdinalIgnoreCase))
        {
            ExecuteInsert(dmlSql, wal, executor);
        }
        else if (first.Equals(UpdateKeyword, StringComparison.OrdinalIgnoreCase))
        {
            // issue #917 (the reporter's real-server run): `WITH … UPDATE … FROM cte` runs the UPDATE with the CTEs in
            // scope, but it skipped the single-source FROM rewrite the plain statement gets in ExecuteInternal — so
            // the FROM was still in the UPDATE and `cte.id` came back as "no such column". The rewrite turns it into
            // the correlated EXISTS form, whose subqueries read the CTE through this executor.
            RewriteSqliteUpdateFrom(ref dmlSql, ref parts);
            ExecuteUpdate(dmlSql, wal, executor);
        }
        else if (first.Equals(DeleteKeyword, StringComparison.OrdinalIgnoreCase))
        {
            ExecuteDelete(dmlSql, wal, executor);
        }
        else
        {
            throw new InvalidOperationException($"Unsupported SQL statement: {first} {second}");
        }

        return _pendingQueryResults is { Count: > 0 } ? [.. _pendingQueryResults] : [];
    }

    /// <summary>Runs a parsed query node (a SELECT, a set operation or a WITH statement) on <paramref name="executor"/>.</summary>
    /// <param name="executor">The executor whose scope (parameters, CTEs) the query reads.</param>
    /// <param name="node">The parsed query.</param>
    /// <returns>The query's rows.</returns>
    private static List<Dictionary<string, object>> ExecuteQueryNode(AstExecutor executor, SqlNode node) => node switch
    {
        SelectNode select => executor.ExecuteSelect(select),
        SetOperationNode setOperation => executor.ExecuteSetOperation(setOperation),
        WithNode with => executor.ExecuteWith(with),
        ValuesNode values => executor.ExecuteValues(values),
        _ => throw new SqlSyntaxException(
            $"Cannot parse SQL statement: expected a query, got a {node.GetType().Name}.", string.Empty),
    };

    /// <summary>
    /// Internal method to execute a SQL statement.
    /// ✅ MODERNIZED: Uses C# 15 pattern matching with string equality checking.
    /// </summary>
    /// <param name="sql">The SQL statement to execute.</param>
    /// <param name="parts">The parsed SQL parts.</param>
    /// <param name="wal">The Write-Ahead Log instance for recording changes.</param>
    /// <param name="noEncrypt">If true, bypasses encryption for this query.</param>
    private void ExecuteInternal(string sql, string[] parts, IWAL? wal = null, bool noEncrypt = false)
    {
        ArgumentNullException.ThrowIfNull(parts);
        using var connection = SqlScalarExpression.UseConnection(this, sql);
        if (parts.Length == 0)
            throw new InvalidOperationException("SQL statement is empty");

        // Issue #1029: `FOR JSON PATH|AUTO` has no serializer in any profile — refused by name here for every route,
        // so the SELECT path cannot read the clause as nothing and answer the plain rows.
        ForJsonClause.Refuse(sql, IsTSqlProfile);

        if (IsParenthesizedQuery(sql) ||
            parts[0].TrimEnd(';').Equals(SqlConstants.VALUES, StringComparison.OrdinalIgnoreCase))
        {
            _ = ExecuteQueryInternal(sql, parts, noEncrypt, wal: wal);
            return;
        }

        RewriteSqliteUpdateFrom(ref sql, ref parts);
        RewriteInTable(ref sql, ref parts);
        RewritePostfixNullTests(ref sql, ref parts);
        RewriteDoubledQuoteNames(ref sql, ref parts);
        ExpandViewReferences(ref sql, ref parts);
        RewriteSchemaSources(ref sql, ref parts, null);
        ResolveRowIdNames(ref sql, ref parts);
        _readsHiddenColumns = MentionsHiddenColumn(sql);
        ResolveWhereAliases(ref sql, ref parts);
        CanonicalizeColumnNames(ref sql, ref parts);

        // §11 instrumentation (2026-09-16): the two uppercased word copies the dispatch switch used to need.
        long classifyStart = Diagnostics.WritePathProfiler.Stamp();

        var first = parts[0].AsSpan().TrimEnd(';');
        var second = parts.Length > 1 ? parts[1].AsSpan() : ReadOnlySpan<char>.Empty;
        Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.Classify, classifyStart);

        // Hot DML dispatch on spans: every comparison is OrdinalIgnoreCase, so the old pair of ToUpperInvariant
        // copies per statement was pure allocation. Rare statements and unsupported wording keep the original
        // switch (and its exact error message). A single-word statement keeps its terminator through the split
        // (`VACUUM;` is one token), so the keyword is trimmed before dispatch, as before.
        if (first.Equals(SqlConstants.SELECT, StringComparison.OrdinalIgnoreCase))
        {
            ExecuteSelect(sql, parts, noEncrypt);
            return;
        }

        // A WITH query through ExecuteSQL / ExecuteNonQuery runs as a SELECT does there, its rows left unread, as in
        // SQLite, and a WITH before INSERT, UPDATE or DELETE runs that statement. It was refused as "Unsupported SQL
        // statement: WITH <name>".
        if (first.Equals("WITH", StringComparison.OrdinalIgnoreCase))
        {
            _ = ExecuteQueryInternal(sql, parts, noEncrypt, wal: wal);
            return;
        }

        // SQLite's conflict clause — INSERT OR REPLACE|IGNORE|ABORT|FAIL|ROLLBACK INTO … and the REPLACE INTO alias —
        // runs the insert with that policy: OR REPLACE deletes the rows the new row conflicts with, OR IGNORE skips a
        // conflicting row. It was refused as "Unsupported SQL statement: INSERT OR" / "REPLACE INTO".
        if (TryReadInsertConflictPolicy(sql, parts, out var conflictSql, out var conflictPolicy))
        {
            ExecuteInsert(conflictSql, wal, conflictPolicy: conflictPolicy);
            return;
        }

        if (first.Equals(SqlConstants.INSERT, StringComparison.OrdinalIgnoreCase) &&
            second.Equals(SqlConstants.INTO, StringComparison.OrdinalIgnoreCase))
        {
            ExecuteInsert(sql, wal);
            return;
        }

        if (first.Equals(UpdateKeyword, StringComparison.OrdinalIgnoreCase))
        {
            ExecuteUpdate(sql, wal);
            return;
        }

        if (first.Equals(DeleteKeyword, StringComparison.OrdinalIgnoreCase))
        {
            ExecuteDelete(sql, wal);
            return;
        }

        var firstWord = parts[0].ToUpperInvariant().TrimEnd(';');
        var secondWord = parts.Length > 1 ? parts[1].ToUpperInvariant() : string.Empty;

        // Route to appropriate handler based on command type using modern switch
        // ✅ C# 15: Tuple pattern matching for SQL command dispatch
        switch ((firstWord, secondWord))
        {
            case (SqlConstants.CREATE, SqlConstants.TABLE):
                ExecuteCreateTable(sql, parts, wal);
                break;

            case (SqlConstants.CREATE, "SEQUENCE") when parts.Length > 2:
                ExecuteCreateSequence(sql);
                break;

            case (SqlConstants.CREATE, "SCHEMA") when parts.Length > 2:
                ExecuteCreateSchema(sql);
                break;

            case ("DROP", "SCHEMA") when parts.Length > 2:
                ExecuteDropSchema(sql, wal);
                break;

            case ("DROP", "SEQUENCE") when parts.Length > 2:
                ExecuteDropSequence(sql);
                break;

            case ("TRUNCATE", "TABLE"):
                ExecuteTruncateTable(sql, wal);
                break;

            case (SqlConstants.CREATE, "INDEX"):
                ExecuteCreateIndex(sql, parts, wal);
                break;

            case (SqlConstants.CREATE, "UNIQUE"):
                ExecuteCreateIndex(sql, parts, wal);
                break;

            // Issue #931: SQL Server writes the index kind between UNIQUE and INDEX — CREATE [UNIQUE] [NON]CLUSTERED INDEX.
            // Both spellings reach ExecuteCreateIndex, which accepts NONCLUSTERED and refuses CLUSTERED with its own
            // message instead of the dispatch's "Unsupported SQL statement: CREATE NONCLUSTERED".
            case (SqlConstants.CREATE, "NONCLUSTERED") when parts.Length > 2:
            case (SqlConstants.CREATE, "CLUSTERED") when parts.Length > 2:
                ExecuteCreateIndex(sql, parts, wal);
                break;

            case (SqlConstants.INSERT, SqlConstants.INTO):
                ExecuteInsert(sql, wal);
                break;

            case (UpdateKeyword, _):
                ExecuteUpdate(sql, wal);
                break;

            case (DeleteKeyword, _):
                ExecuteDelete(sql, wal);
                break;

            case ("EXPLAIN", _):
                ExecuteExplain(parts);
                break;

            case (SqlConstants.SELECT, _):
                ExecuteSelect(sql, parts, noEncrypt);
                break;

            case ("DROP", "TABLE") when parts.Length > 1:
                ExecuteDropTable(parts, sql, wal);
                break;

            case ("DROP", "INDEX") when parts.Length > 1:
                ExecuteDropIndex(parts, sql, wal);
                break;

            // Phase 5: Vector Index DDL
            case (SqlConstants.CREATE, "VECTOR") when parts.Length > 2
                && parts[2].Equals("INDEX", StringComparison.OrdinalIgnoreCase):
                ExecuteCreateVectorIndex(sql, parts, wal);
                break;

            // Issue #957: CREATE JSON INDEX … FOR ('$.path') — the SQL/JSON tier-4 path index. A DROP goes through
            // DROP INDEX, which removes any declared definition by name.
            case (SqlConstants.CREATE, "JSON") when parts.Length > 2
                && parts[2].Equals("INDEX", StringComparison.OrdinalIgnoreCase):
                ExecuteCreateJsonIndex(sql, parts, wal);
                break;

            case ("DROP", "VECTOR") when parts.Length > 2
                && parts[2].Equals("INDEX", StringComparison.OrdinalIgnoreCase):
                ExecuteDropVectorIndex(sql, parts, wal);
                break;

            case ("ALTER", SqlConstants.TABLE) when parts.Length > 1:
                ExecuteAlterTable(parts, sql, wal);
                break;

            // Issue #934: SQL Server's index maintenance statement. REBUILD/REORGANIZE are documented no-ops,
            // DISABLE/REENABLE/SET are refused by name (IndexMaintenanceSql.ApplyAlterIndex).
            case ("ALTER", "INDEX") when parts.Length > 2:
                ExecuteAlterIndex(sql);
                break;

            case ("VACUUM", _):
                ExecuteVacuum(sql);
                break;

            // Phase 1.3: Stored Procedures
            case (SqlConstants.CREATE, "PROCEDURE") when parts.Length > 2:
                ExecuteCreateProcedure(sql, parts, wal);
                break;

            case ("DROP", "PROCEDURE") when parts.Length > 2:
                ExecuteDropProcedure(sql, parts, wal);
                break;

            case ("EXEC", _) when parts.Length > 1:
                ExecuteExecProcedure(sql, parts);
                break;

            // Issue #901: PostgreSQL's CALL spelling for a procedure invocation — positional arguments in parentheses.
            case ("CALL", _) when parts.Length > 1:
                ExecuteCallProcedure(sql);
                break;

            // Phase 1.3: Views
            case (SqlConstants.CREATE, "VIEW") when parts.Length > 2:
                ExecuteCreateView(sql, parts, wal);
                break;

            case (SqlConstants.CREATE, "MATERIALIZED") when parts.Length > 3:
                ExecuteCreateView(sql, parts, wal);
                break;

            case ("DROP", "VIEW") when parts.Length > 2:
                ExecuteDropView(sql, parts, wal);
                break;

            // Phase 1.4: Triggers
            case (SqlConstants.CREATE, "TRIGGER") when parts.Length > 2:
                ExecuteCreateTrigger(sql, parts, wal);
                break;

            case ("DROP", "TRIGGER") when parts.Length > 2:
                ExecuteDropTrigger(sql, parts, wal);
                break;

            // SQLite's schema-discovery pragmas. PRAGMA table_info is answered with rows by ExecuteQuery
            // (SqlPragma); this branch keeps ExecuteSQL/ExecuteNonQuery from rejecting a pragma as an unknown
            // statement, and names an unsupported one instead of echoing two upper-cased tokens.
            case ("PRAGMA", _):
                ExecutePragma(sql);
                break;

            default:
                throw new InvalidOperationException($"Unsupported SQL statement: {firstWord} {secondWord}");
        }
    }

    /// <summary>Executes a statement that starts with a parenthesized query expression, when it is one.</summary>
    private bool TryExecuteParenthesizedQuery(
        string sql,
        string[] parts,
        bool noEncrypt,
        Dictionary<string, object?>? parameters,
        out List<Dictionary<string, object>> rows)
    {
        rows = [];
        if (!IsParenthesizedQuery(sql) &&
            !parts[0].TrimEnd(';').Equals(SqlConstants.VALUES, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var queryText = parameters is { Count: > 0 } ? SqlParser.BindParameters(sql, parameters) : sql;
        var queryParts = SqlLiteralScanner.SplitStatement(queryText);
        RewriteInTable(ref queryText, ref queryParts);
        rows = ExecuteQueryNode(new AstExecutor(this.tables, noEncrypt) { ReadsHiddenColumns = _readsHiddenColumns }, ParseStrictWithEnhancedParser(queryText));
        return true;
    }

    /// <summary>
    /// Internal method to execute a query and return results without printing to console.
    /// </summary>
    /// <param name="sql">The SQL query to execute.</param>
    /// <param name="parts">The parsed SQL parts.</param>
    /// <param name="noEncrypt">If true, bypasses encryption for this query.</param>
    /// <returns>A list of dictionaries representing the query results.</returns>
    private List<Dictionary<string, object>> ExecuteQueryInternal(
        string sql, string[] parts, bool noEncrypt = false, Dictionary<string, object?>? parameters = null, IWAL? wal = null)
    {
        if (parts.Length == 0) return [];

        // Issue #1029: `FOR JSON PATH|AUTO` is refused by name on every query route and in every profile (the T-SQL
        // profile words it as "not supported yet"; Native/Postgres as a T-SQL spelling this engine does not answer).
        ForJsonClause.Refuse(sql, IsTSqlProfile);

        if (IsTSqlProfile && TryExecuteTsqlDeclaration(sql, null))
        {
            return [];
        }

        // Issue #937: SQL Server's built-in EXEC sp_helpindex 't' returns a row set; under the T-SQL profile it is
        // answered here, on every route a query takes (the cached-plan route included).
        if (IsTSqlProfile && TryExecuteTsqlHelpIndex(sql) is { } helpIndexRows)
        {
            return helpIndexRows;
        }

        string pgSql = PreprocessPostgresSql(sql);
        if (IsTSqlProfile)
        {
            pgSql = PreprocessTSqlSql(pgSql);
        }

        var pgParameters = parameters;
        bool pgParametersChanged = TryNormalizePostgresParameters(ref pgSql, ref pgParameters);
        if (pgSql != sql || pgParametersChanged)
        {
            sql = pgSql;
            parameters = pgParameters;
            parts = SqlLiteralScanner.SplitStatement(sql);
        }

        using var connection = SqlScalarExpression.UseConnection(this, sql);

        // A parenthesized query expression — `(SELECT …) UNION ALL (SELECT …)` — is read by the AST parser and executor;
        // the legacy paths expect the first token to be SELECT.
        if (TryExecuteParenthesizedQuery(sql, parts, noEncrypt, parameters, out var parenthesizedRows))
        {
            return parenthesizedRows;
        }

        // PostgreSQL profile: rewrite `expr::type` casts into ANSI CAST before the legacy cast refusal below.
        if (RewritePostgresCasts(sql) is { } castRewritten && !ReferenceEquals(castRewritten, sql) && castRewritten != sql)
        {
            sql = castRewritten;
            parts = SqlLiteralScanner.SplitStatement(sql);
        }

        // rowid reads the INTEGER PRIMARY KEY (SqlParser.RowId), WHERE reads a select-list alias that is no column
        // (SqlParser.WhereAliases), and a column name in another case
        // than the table declares is that column (SqlParser.ColumnNameCase), and x ISNULL is x IS NULL
        // (SqlParser.PostfixNull), as in SQLite.
        RewritePostfixNullTests(ref sql, ref parts);
        RewriteDoubledQuoteNames(ref sql, ref parts);
        ExpandViewReferences(ref sql, ref parts);
        ResolveRowIdNames(ref sql, ref parts);
        _readsHiddenColumns = MentionsHiddenColumn(sql);
        ResolveWhereAliases(ref sql, ref parts);
        CanonicalizeColumnNames(ref sql, ref parts);

        // Issue #674: a non-SELECT statement that carries parameters goes through the parameter-object path when it is
        // an INSERT / UPDATE the AST reads completely (step 2); everything else keeps the behaviour it had, with the
        // values rendered into the text (the documented fallback).
        if (parameters is { Count: > 0 } &&
            !string.Equals(parts[0], SqlConstants.SELECT, StringComparison.OrdinalIgnoreCase))
        {
            if (TryExecuteDmlWithParameters(sql, parameters, wal: null))
            {
                return _pendingQueryResults is { Count: > 0 } ? [.. _pendingQueryResults] : [];
            }

            sql = SqlParser.BindParameters(sql, parameters);
            parts = SqlLiteralScanner.SplitStatement(sql);
            parameters = null;
        }

        RewriteInTable(ref sql, ref parts);

        bool isWith = parts[0].Equals("WITH", StringComparison.OrdinalIgnoreCase);
        if (isWith || parts[0].Equals(SqlConstants.SELECT, StringComparison.OrdinalIgnoreCase))
        {
            UnquoteFunctionNames(ref sql, ref parts);
        }

        // ─── PRAGMA table_info(name) ──────────────────────────────────────
        // SQLite's schema probe (and FluentMigrator's ColumnExists / DefaultValueExists). Issue #546: directory
        // storage threw "Unsupported SQL statement: PRAGMA TABLE_INFO('PEOPLE')" while single-file storage
        // answered it; both now answer through SqlPragma, the single implementation.
        // index_list, index_info and foreign_key_list are answered the same way (SqlParser.SchemaTables).
        if (TryExecuteSchemaPragma(sql, out var pragmaRows))
        {
            return pragmaRows;
        }

        // sqlite_master / sqlite_schema and the table-valued pragmas (pragma_table_info(name), issue #852, and its
        // siblings) become derived tables of their rows, so the normal SELECT/WHERE/ORDER/GROUP/JOIN paths answer them.
        RewriteSchemaSources(ref sql, ref parts, parameters);

        // ─── WITH [RECURSIVE] CTE ─────────────────────────────────────────
        // Parsed in full and run by the AST executor: any number of CTEs, each a SELECT or a set operation, recursive
        // ones included, read by the outer query and its subqueries like tables. The regex handler this replaces read
        // one CTE with a column list and could not read a table.
        if (isWith)
        {
            return ExecuteWithStatement(sql, noEncrypt, wal);
        }

        if (string.Equals(parts[0], SqlConstants.SELECT, StringComparison.OrdinalIgnoreCase))
            return ExecuteSelectQuery(sql, parts, noEncrypt, parameters);
        _pendingQueryResults = [];
        ExecuteInternal(sql, parts, wal: null, noEncrypt: noEncrypt);
        return _pendingQueryResults is { Count: > 0 } ? [.. _pendingQueryResults] : [];
    }

    /// <summary>
    /// The rows an INSERT takes from a query: its SELECT or WITH query's rows, or, for VALUES whose items hold a subquery,
    /// each row's items read as a SELECT. Null for any other INSERT, which the VALUES path reads.
    /// </summary>
    /// <param name="source">The text after the table name and column list.</param>
    /// <param name="withExecutor">
    /// The executor of a WITH clause that precedes the INSERT, when there is one: the source query runs in it, so a CTE of
    /// the clause is in scope.
    /// </param>
    private List<Dictionary<string, object>>? ReadInsertSourceRows(string source, AstExecutor? withExecutor = null)
    {
        bool isSelect = source.StartsWith(SqlConstants.SELECT, StringComparison.OrdinalIgnoreCase);
        if (isSelect ||
            (source.StartsWith("WITH", StringComparison.OrdinalIgnoreCase) && source.Length > 4 && char.IsWhiteSpace(source[4])))
        {
            // A WITH query runs through ExecuteQueryInternal like any other. It fell through to the VALUES path, which
            // found no VALUES keyword and inserted nothing.
            if (withExecutor is not null)
            {
                return ExecuteQueryNode(withExecutor, ParseStrictWithEnhancedParser(source));
            }

            return isSelect
                ? ExecuteSelectQuery(source, source.Split(' ', StringSplitOptions.RemoveEmptyEntries), noEncrypt: false)
                : ExecuteQueryInternal(source, SqlLiteralScanner.SplitStatement(source));
        }

        if (!source.StartsWith(SqlConstants.VALUES, StringComparison.OrdinalIgnoreCase) || !ContainsSubquery(source) ||
            FirstTopLevelKeyword(source, 0, "ON") >= 0)
        {
            return null;
        }

        var rows = new List<Dictionary<string, object>>();
        foreach (var tuple in SqlInPredicate.SplitTopLevelComma(source[SqlConstants.VALUES.Length..].Trim()))
        {
            var text = tuple.Trim();
            if (text.Length < 2 || text[0] != '(' || text[^1] != ')')
            {
                return null;
            }

            // Each item is aliased by position, so two equal items stay two columns.
            var items = SqlInPredicate.SplitTopLevelComma(text[1..^1]);
            var select = SqlConstants.SELECT + " " + string.Join(", ", items.Select(static (item, i) => $"{item.Trim()} AS c{i}"));
            rows.AddRange(withExecutor is null
                ? ExecuteSelectQuery(select, select.Split(' ', StringSplitOptions.RemoveEmptyEntries), noEncrypt: false)
                : ExecuteQueryNode(withExecutor, ParseStrictWithEnhancedParser(select)));
        }

        return rows;
    }

    /// <summary>
    /// Whether the text after an INSERT's table name is <c>DEFAULT VALUES</c> (both keywords, case-insensitive).
    /// </summary>
    /// <param name="text">The trimmed statement text after the table name and unused column list.</param>
    /// <returns><see langword="true"/> for <c>DEFAULT VALUES</c>.</returns>
    private static bool IsDefaultValuesClause(string text)
    {
        ReadOnlySpan<char> span = text.AsSpan().Trim();
        const string DefaultKeyword = "DEFAULT";
        const string ValuesKeyword = "VALUES";
        if (span.Length <= DefaultKeyword.Length ||
            !span.StartsWith(DefaultKeyword, StringComparison.OrdinalIgnoreCase) ||
            !char.IsWhiteSpace(span[DefaultKeyword.Length]))
        {
            return false;
        }

        var rest = span[DefaultKeyword.Length..].Trim();
        return rest.Equals(ValuesKeyword, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Executes INSERT statement with modern C# 15 patterns.
    /// Uses StringBuilder and modern null-coalescing patterns.
    /// ✅ FIXED: Now properly handles multi-row INSERT like VALUES (1, 'a'), (2, 'b')
    /// ✅ AUTO-ROWID: Skips internal _rowid column when user doesn't specify it.
    /// </summary>
    private void ExecuteInsert(
        string sql, IWAL? wal, AstExecutor? withExecutor = null, InsertConflictPolicy conflictPolicy = InsertConflictPolicy.None)
    {
        if (this.isReadOnly) throw new ReadOnlyDatabaseException("Cannot insert in readonly mode");
        LastChanges = 0;
        var returningColumns = TryExtractReturningColumns(sql, out var sqlWithoutReturning);
        // SQLite's trailing upsert clause (ON CONFLICT [(columns)] DO NOTHING | DO UPDATE SET … [WHERE …]); the
        // statement is parsed without it so the VALUES/SELECT source reads clean. The AST parser already read the
        // clause but no execution path applied it (the insert raised its key violation).
        var onConflictClause = TryReadInsertOnConflictClause(sqlWithoutReturning, out var sqlWithoutOnConflict);

        // The object name is read as an identifier token, not as "everything up to the next space": a statement
        // may be laid out with newlines or tabs (linq2db's SQLite dialect, DbUp and most pretty-printers emit
        // INSERT INTO\n\t[table]\n(\n\t…\n)), and a bare space scan then takes the first space *inside a string
        // literal* as the end of the table name.
        var insertSql = sqlWithoutOnConflict.AsSpan();
        if (!SqlIdentifierScanner.TryFindInsertTarget(insertSql, out var tableStart, out var tableEnd))
        {
            throw new InvalidOperationException($"Unrecognised INSERT statement: {sql}");
        }

        var tableName = SqlIdentifierScanner.IdentifierText(insertSql[tableStart..tableEnd]);
        if (!this.tables.TryGetValue(tableName, out var table))
            throw new InvalidOperationException(NoSuchWritableTable(tableName));

        if (returningColumns is not null)
        {
            ThrowIfUnknownReturningColumn(returningColumns, table);
        }

        var rest = insertSql[tableEnd..].ToString();
        List<string>? insertColumns = null;
        if (rest.TrimStart().StartsWith('('))
        {
            var colStart = rest.IndexOf('(') + 1;
            var colEnd = rest.IndexOf(')', colStart);
            insertColumns = [.. rest[colStart..colEnd].Split(',').Select(c => c.Trim().Trim('"', '[', ']', '`'))];
            rest = rest[(colEnd + 1)..];
            for (int columnIndex = 0; columnIndex < insertColumns.Count; columnIndex++)
            {
                int knownIndex = table.Columns.FindIndex(column =>
                    string.Equals(column, insertColumns[columnIndex], StringComparison.OrdinalIgnoreCase));
                if (knownIndex < 0)
                {
                    throw new InvalidOperationException(
                        $"table {tableName} has no column named {insertColumns[columnIndex]}");
                }

                insertColumns[columnIndex] = table.Columns[knownIndex];
            }

            // SQLite: `cannot INSERT into generated column "total"` (SqlParser.GeneratedColumns).
            GeneratedColumnWrites.ThrowIfInsertNamesGenerated(table, insertColumns, EffectiveDialect);
        }

        // PostgreSQL: a GENERATED ALWAYS identity column takes a value only under OVERRIDING SYSTEM VALUE. The clause
        // was read past as noise, so every explicit value was stored.
        bool overridingSystemValue = GeneratedColumnWrites.ReadOverridingSystemValue(ref rest);
        bool checkIdentityAlways = !overridingSystemValue && GeneratedColumnWrites.HasIdentityAlways(table);

        // Issue #940: under the T-SQL profile an explicit value for an IDENTITY column is refused unless
        // SET IDENTITY_INSERT <table> ON is in effect for that table in this session; with it on, the statement has to
        // name its columns (SQL Server Msg 8101) and the identity counter moves past every value written.
        int tsqlIdentityOrdinal = IsTSqlProfile ? IdentityOrdinalOf(table) : -1;
        bool tsqlIdentityInsertOn = tsqlIdentityOrdinal >= 0 && IsTsqlIdentityInsertOn(table.Name);
        long? tsqlIdentityHighWater = null;

        // An upsert's DO UPDATE SET is an UPDATE: it may not assign a generated column either.
        if (onConflictClause is { Action: InsertOnConflictAction.DoUpdate })
        {
            GeneratedColumnWrites.ThrowIfUpdateSetsGenerated(table, onConflictClause.Assignments, EffectiveDialect);
        }

        // ─── INSERT INTO … SELECT / WITH (no VALUES keyword) ──────────────
        // Also VALUES whose items hold a subquery: each row is read as a SELECT of its items, which the SELECT path
        // evaluates; the VALUES path below reads literals and refused `((SELECT MAX(id) FROM a), 'v')`.
        var restTrimmed = rest.Trim();

        // INSERT INTO t DEFAULT VALUES: one row built from the column defaults and the generated primary key. Without
        // this the statement fell through to the VALUES path, found no tuple and inserted nothing (a silent no-op
        // on both storages).
        if (IsDefaultValuesClause(restTrimmed))
        {
            if (insertColumns is not null)
            {
                throw new InvalidOperationException(
                    $"INSERT INTO '{tableName}' (columns) DEFAULT VALUES is not valid SQL; write INSERT INTO '{tableName}' DEFAULT VALUES without a column list.");
            }

            var defaultRow = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            FireTriggers(tableName, TriggerTiming.Before, TriggerEvent.Insert, newRow: defaultRow);
            table.Insert(defaultRow);
            FireTriggers(tableName, TriggerTiming.After, TriggerEvent.Insert, newRow: defaultRow);
            LastChanges = 1;
            _totalChanges += 1;
            int defaultRowIdColumn = -1;
            for (int i = 0; i < table.ColumnTypes.Count; i++)
            {
                if (table.ColumnTypes[i] is DataType.Integer or DataType.Long)
                {
                    defaultRowIdColumn = i;
                    break;
                }
            }

            if (defaultRowIdColumn >= 0
                && defaultRow.TryGetValue(table.Columns[defaultRowIdColumn], out var defaultRowId)
                && defaultRowId is not null and not DBNull)
            {
                PublishLastInsertRowId(Convert.ToInt64(defaultRowId));
            }
            else
            {
                PublishLastInsertRowId(_lastInsertRowId + 1);
            }

            if (returningColumns is not null)
            {
                _pendingQueryResults = ProjectReturningRows(
                    [new Dictionary<string, object>(defaultRow, StringComparer.OrdinalIgnoreCase)],
                    returningColumns);
            }

            wal?.Log(sqlWithoutReturning);
            return;
        }

        // Without a column list the values go to the writable columns only: a generated column is left out of the
        // implicit list, as in SQLite, so `INSERT INTO items VALUES (1, 3, 2.5)` fills id, qty and price and a value
        // for the generated column is one value too many. Spelled as the explicit list from here on.
        bool explicitColumnList = insertColumns is not null;
        bool implicitSkipsGenerated = !explicitColumnList && GeneratedColumnWrites.HasGeneratedColumns(table);
        if (implicitSkipsGenerated)
        {
            insertColumns = GeneratedColumnWrites.ImplicitInsertColumns(table, column => IsHiddenStorageColumn(table, column));
        }

        // Under the Sqlite profile an ON CONFLICT target that is no key of the table is refused before anything runs.
        ThrowIfConflictTargetMatchesNoKey(table, onConflictClause);

        // A statement that sets the integer rowid itself has it checked for uniqueness, row by row, before the write.
        var rowIdGuard = RowIdGuard.For(tableName, table, insertColumns);

        var sourceRows = ReadInsertSourceRows(restTrimmed, withExecutor);
        if (sourceRows is not null)
        {
            // The values go to the columns by position, as in SQLite: to the column list, or to the table's columns
            // (the hidden _rowid aside). Without a column list they were matched by name, so `SELECT id + 10, name`
            // inserted no id.
            var destColumns = insertColumns ??
                [.. table.Columns.Where(c => !IsHiddenStorageColumn(table, c))];
            if (tsqlIdentityOrdinal >= 0)
            {
                tsqlIdentityHighWater = TsqlIdentityInsert.CheckExplicitValues(
                    tableName, tsqlIdentityOrdinal, table, destColumns,
                    sourceRows.Select(static r => (IReadOnlyList<object?>)[.. r.Values]),
                    explicitColumnList, tsqlIdentityInsertOn);
            }

            if (sourceRows.Count > 0)
            {
                if (implicitSkipsGenerated)
                {
                    GeneratedColumnWrites.ThrowIfTooManyImplicitValues(tableName, sourceRows[0].Count, destColumns.Count);
                }

                if (checkIdentityAlways)
                {
                    GeneratedColumnWrites.ThrowIfInsertWritesIdentityAlways(
                        table, destColumns, sourceRows.Select(static r => (IReadOnlyList<object?>)[.. r.Values]));
                }

                ThrowIfValueCountDiffers(tableName, sourceRows[0].Count, destColumns.Count, explicitColumnList);
            }
            else if (RefusesWhatSqliteRefuses &&
                     restTrimmed.StartsWith(SqlConstants.SELECT, StringComparison.OrdinalIgnoreCase))
            {
                // SQLite checks an INSERT ... SELECT's arity when the statement is prepared, even when the query
                // returns no rows. Derive the output count from the select list, expanding a simple SELECT * from a
                // known table to that table's visible columns.
                int derivedColumns = DeriveSelectOutputCount(restTrimmed);
                if (derivedColumns > 0)
                {
                    ThrowIfValueCountDiffers(tableName, derivedColumns, destColumns.Count, explicitColumnList);
                }
            }

            var affectedFromSelect = new List<Dictionary<string, object>>();
            int insertedFromSelectCount = 0;
            int updatedFromSelectCount = 0;
            foreach (var sourceRow in sourceRows)
            {
                var newRow = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                for (int ci = 0; ci < destColumns.Count; ci++)
                {
                    var destCol = destColumns[ci];
                    var srcKey = sourceRow.Keys.ElementAtOrDefault(ci);
                    if (srcKey is not null && sourceRow.TryGetValue(srcKey, out var sv))
                    {
                        newRow[destCol] = sv;
                    }
                    else if (insertColumns is not null)
                    {
                        newRow[destCol] = DBNull.Value;
                    }
                }
                if (rowIdGuard is not null &&
                    ResolveRowIdConflict(rowIdGuard, tableName, table, newRow, conflictPolicy, onConflictClause, out var rowIdUpdated))
                {
                    if (rowIdUpdated is not null)
                    {
                        updatedFromSelectCount++;
                        if (returningColumns is not null)
                        {
                            affectedFromSelect.Add(rowIdUpdated);
                        }
                    }

                    continue; // OR IGNORE / DO NOTHING skipped the row, or DO UPDATE updated the row holding its rowid
                }

                FireTriggers(tableName, TriggerTiming.Before, TriggerEvent.Insert, newRow: newRow);
                if (ApplyInsertConflictPolicies(
                        tableName, table, newRow, conflictPolicy, onConflictClause, out var updatedRow))
                {
                    if (updatedRow is not null)
                    {
                        updatedFromSelectCount++;
                        if (returningColumns is not null)
                        {
                            affectedFromSelect.Add(updatedRow);
                        }
                    }

                    continue; // OR IGNORE / ON CONFLICT DO NOTHING skipped the row; DO UPDATE updated the stored one
                }

                SqlForeignKeyEnforcement.ValidateInsert(tables, table, newRow);
                table.Insert(newRow);
                FireTriggers(tableName, TriggerTiming.After, TriggerEvent.Insert, newRow: newRow);
                insertedFromSelectCount++;
                if (returningColumns is not null)
                {
                    affectedFromSelect.Add(new Dictionary<string, object>(newRow, StringComparer.OrdinalIgnoreCase));
                }
            }
            int changedFromSelect = insertedFromSelectCount + updatedFromSelectCount;
            LastChanges = changedFromSelect;
            _totalChanges += changedFromSelect;
            if (insertedFromSelectCount > 0) PublishLastInsertRowId(_lastInsertRowId + 1);
            if (returningColumns is not null)
            {
                _pendingQueryResults = ProjectReturningRows(affectedFromSelect, returningColumns);
            }

            if (tsqlIdentityHighWater is { } highWaterFromSelect)
            {
                TsqlIdentityInsert.AdvanceCounter(table, tsqlIdentityOrdinal, highWaterFromSelect);
            }
            // §2 instrumentation: the INSERT … SELECT branch's per-statement WAL call, stamped like the
            // VALUES path's so the two cannot disagree about what wal-append costs.
            long walSelectStart = Diagnostics.WritePathProfiler.Stamp();
            wal?.Log(sqlWithoutReturning);
            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.WalAppend, walSelectStart);
            return;
        }
        // ──────────────────────────────────────────────────────────────────
        var valuesStart = rest.IndexOf("VALUES", StringComparison.OrdinalIgnoreCase) + "VALUES".Length;
        var valuesRest = rest[valuesStart..].Trim();
        // §2 instrumentation (2026-09-15): the statement text had no attribution on this path at all. This
        // covers the one-pass VALUES scan; the per-row, per-column literal conversion is RowBuild.
        long parseStart = Diagnostics.WritePathProfiler.Stamp();
        List<List<string>> allRowValues = ParseMultiRowInsertValues(valuesRest);
        Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.Parse, parseStart);
        var tableAsTable = table as Table;
        bool skipInternalRowId = insertColumns is null;
        // A per-row dictionary snapshot is only needed for RETURNING; the common INSERT without that
        // clause used to copy every inserted row into a second dictionary (pure overhead — the row was
        // just built and handed to table.Insert).
        var needsReturning = returningColumns is not null;
        List<Dictionary<string, object>>? returningRows = needsReturning ? [] : null;
        int insertedCount = 0;
        int updatedCount = 0;
        Dictionary<string, object>? lastInsertedRow = null;

        // SQLite compatibility: last_insert_rowid reports the first INTEGER/Long column of the last
        // inserted row. In VirtualInteger mode the persisted virtual rowid wins over user columns.
        int firstIntColIdx = LastInsertRowIdColumn(table);
        // Column mapping resolved once per statement. The previous form ran table.Columns.IndexOf(col) for
        // every value of every row — a list scan per value — and the profiler measured this stage at
        // 536 B/row and 7.4% of the pass.
        int[]? insertColumnIndexes = null;
        if (insertColumns is not null)
        {
            insertColumnIndexes = new int[insertColumns.Count];
            for (int i = 0; i < insertColumns.Count; i++)
            {
                insertColumnIndexes[i] = table.Columns.IndexOf(insertColumns[i]);
            }
        }

        // Known issue 7, safety net: a value that splits its literal at a comma used to land in the NEXT column
        // (SharpAgent saw an embedding column receive "… iterations)") or fail later as an unrelated parse error.
        // A tuple that produces more values than the statement can consume is malformed, so it is rejected here —
        // before any row is written — naming the table, the tuple and both counts. Fewer values stays legal under
        // the Native profile: that is the documented missing-value path, and the column falls to NULL. The Sqlite
        // profile refuses any count but the column count, as SQLite does (ThrowIfValuesShapeIsRefused).
        int expectedValueCount = insertColumns?.Count ?? table.Columns.Count - HiddenStorageColumnCount(table);
        if (implicitSkipsGenerated && allRowValues.Count > 0)
        {
            GeneratedColumnWrites.ThrowIfTooManyImplicitValues(tableName, allRowValues.Max(static r => r.Count), expectedValueCount);
        }

        if (checkIdentityAlways)
        {
            var valueColumns = insertColumns ?? [.. table.Columns.Where(c => !IsHiddenStorageColumn(table, c))];
            GeneratedColumnWrites.ThrowIfInsertWritesIdentityAlways(table, valueColumns, allRowValues);
        }

        if (tsqlIdentityOrdinal >= 0)
        {
            var identityColumns = insertColumns ?? [.. table.Columns.Where(c => !IsHiddenStorageColumn(table, c))];
            tsqlIdentityHighWater = TsqlIdentityInsert.CheckExplicitValues(
                tableName, tsqlIdentityOrdinal, table, identityColumns,
                allRowValues.Select(static r => (IReadOnlyList<object?>)[.. r]), explicitColumnList, tsqlIdentityInsertOn);
        }

        ThrowIfValuesShapeIsRefused(tableName, allRowValues, expectedValueCount, explicitColumnList);
        for (int rowIndex = 0; rowIndex < allRowValues.Count; rowIndex++)
        {
            var rowValues = allRowValues[rowIndex];
            if (rowValues.Count > expectedValueCount)
            {
                throw new InvalidOperationException(
                    $"Column count mismatch in INSERT INTO '{tableName}': VALUES tuple {rowIndex} produced " +
                    $"{rowValues.Count} values but {expectedValueCount} can be consumed " +
                    $"({string.Join(", ", insertColumns ?? table.Columns)}). A string literal that ends early " +
                    $"splits the tuple at its own comma; write an embedded quote as a doubled quote ('') " +
                    $"instead of escaping it with a backslash.");
            }
        }

        // Build one row from one VALUES tuple. Shared by the per-row loop and the batched fast path below so
        // the two cannot drift apart on value parsing, column mapping or internal-_rowid skipping.
        int rowIdColumnIndex = table.Columns.IndexOf(Constants.PersistenceConstants.VirtualRowIdColumnName);
        Dictionary<string, object> BuildRowFromValues(List<string> rowValues)
        {
            // §2 instrumentation (2026-09-15): the literal → typed-value conversion plus the dictionary
            // writes — the per-row, per-column cost of the SQL path that the direct batch API never pays,
            // since it is handed native values. Stamped here so it can be told apart from the text scan.
            long buildStart = Diagnostics.WritePathProfiler.Stamp();

            // Sized exactly rather than left at the default: the profiler attributed 536 B/row to this
            // stage, and an unsized dictionary grew its bucket and entry arrays three times for a 6-value
            // row. Capacity is a hint only — the comparer and every observable behaviour are unchanged.
            var row = new Dictionary<string, object>(insertColumns?.Count ?? table.Columns.Count);
            if (insertColumns is null)
            {
                int valueIdx = 0;
                for (int i = 0; i < table.Columns.Count; i++)
                {
                    var col = table.Columns[i];
                    if (skipInternalRowId && IsHiddenStorageColumn(table, col)) continue;
                    var type = table.ColumnTypes[i];
                    row[col] = SqlParser.ParseInsertValue(valueIdx < rowValues.Count ? rowValues[valueIdx] : "NULL", type) ?? DBNull.Value;
                    valueIdx++;
                }
            }
            else
            {
                for (int i = 0; i < insertColumns.Count; i++)
                {
                    var idx = insertColumnIndexes![i];
                    var literal = i < rowValues.Count ? rowValues[i] : "NULL";
                    row[insertColumns[i]] = (rowIdGuard is not null && idx == rowIdColumnIndex
                        ? ParseRowIdLiteral(literal)
                        : SqlParser.ParseInsertValue(literal, table.ColumnTypes[idx])) ?? DBNull.Value;
                }
            }

            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.RowBuild, buildStart);
            return row;
        }

        // ─── Batched INSERT … VALUES ─────────────────────────────────────────
        // One statement carrying N value tuples is a single write unit, but the per-row loop below pays a
        // whole standalone append per row: Storage.AppendBytes opens the file and writes through per record
        // (measured 477.97 µs/record, against 0.43 µs/record once rows share one append and one engine
        // transaction). Handing the statement to Table.InsertBatch buys exactly that — one transaction, one
        // batched append, batched PK/hash-index maintenance.
        //
        // It is only taken when nothing needs the per-row loop: no INSERT trigger (a BEFORE trigger may
        // rewrite the row being inserted and an AFTER trigger must observe it), and — via
        // Table.CanUseBatchedInsert — no CHECK constraint and no unique secondary index, neither of which
        // the batch core validates.
        //
        // ⚠️ The floor is MEASURED, not decorative. Batching opens an engine transaction, so it only pays
        // once the per-row append it removes outweighs that fixed cost: the per-row path costs one arena
        // append per variable-length value PLUS one write-through table append per row, while the batched
        // path costs the arena appends and one batched append for the whole statement.
        //
        // Measured (`--multirowinsert`, 20,000 rows, `SHARPCOREDB_MULTIROW_REPS=1`, same machine):
        //
        //   rows/statement  statements  path     total     µs/row
        //   2,000           10          batched  29.65 s   1,483
        //   1,000           20          batched  28.56 s   1,428
        //   500             40          loop     41.52 s   2,076
        //   100             200         loop     40.46 s   2,023
        //
        // Per-row cost is flat in the statement size on both paths — the loop costs ~2.0 µs/row and the
        // batched path ~1.43, i.e. the ~0.5 ms write-through table append per row that batching removes —
        // so the win does not depend on statement length and only the transaction argues for a floor. Two
        // rows is the smallest statement for which the transaction is amortised.
        //
        // ⚠️ History worth keeping: an earlier run of this work reported "200 statements of 100 rows did not
        // finish inside 300 s" and that single point was used to justify a 1,000-row floor, on the theory
        // that per-statement work scaled with table size. Re-measured in isolation it is 40.5 s — the 300 s
        // reading was machine contention, not the code. The floor was lowered accordingly, because a floor
        // that high silently withholds the win from ordinary statements.
        //
        // One observable difference when the fast path applies: a failure part-way through inserts NOTHING,
        // because the batch core validates every row before writing any. The per-row loop leaves the rows it
        // had already written in place. That matches SQLite, where one multi-row INSERT is one atomic unit.
        const int MinRowsForBatchedInsert = 2;
        // A single-file table takes the batch path too: its InsertBatch validates every row (NOT NULL) before caching
        // any, which makes the statement atomic. Up to 2.1.4 it took the per-row loop, so a failing row
        // left the rows before it in place.
        // A conflict clause that replaces or skips conflicting rows needs the per-row loop below: the batch core writes
        // the rows as they are and would refuse a conflict instead (or insert the duplicate).
        bool useBatchedInsert = conflictPolicy is not (InsertConflictPolicy.Replace or InsertConflictPolicy.Ignore)
            && onConflictClause is null
            && allRowValues.Count >= MinRowsForBatchedInsert
            && table.CanUseBatchedInsert
            && !HasTriggersFor(tableName, TriggerEvent.Insert);
        List<Dictionary<string, object>>? batchedRows = useBatchedInsert
            ? new List<Dictionary<string, object>>(allRowValues.Count)
            : null;

        foreach (var rowValues in allRowValues)
        {
            var row = BuildRowFromValues(rowValues);
            if (rowIdGuard is not null &&
                ResolveRowIdConflict(rowIdGuard, tableName, table, row, conflictPolicy, onConflictClause, out var rowIdUpdated))
            {
                if (rowIdUpdated is not null)
                {
                    updatedCount++;
                    if (needsReturning)
                    {
                        returningRows!.Add(rowIdUpdated);
                    }
                }

                continue; // OR IGNORE / DO NOTHING skipped the row, or DO UPDATE updated the row holding its rowid
            }

            if (batchedRows is not null)
            {
                batchedRows.Add(row);
                continue;
            }

            FireTriggers(tableName, TriggerTiming.Before, TriggerEvent.Insert, newRow: row);

            if (ApplyInsertConflictPolicies(
                    tableName, table, row, conflictPolicy, onConflictClause, out var updatedRow))
            {
                if (updatedRow is not null)
                {
                    updatedCount++;
                    if (needsReturning)
                    {
                        returningRows!.Add(updatedRow);
                    }
                }

                continue; // OR IGNORE / ON CONFLICT DO NOTHING skipped the row; DO UPDATE updated the stored one
            }

            SqlForeignKeyEnforcement.ValidateInsert(tables, table, row);
            table.Insert(row);

            FireTriggers(tableName, TriggerTiming.After, TriggerEvent.Insert, newRow: row);
            insertedCount++;
            lastInsertedRow = row;
            if (needsReturning)
            {
                returningRows!.Add(new Dictionary<string, object>(row, StringComparer.OrdinalIgnoreCase));
            }
        }

        if (batchedRows is not null)
        {
            // Foreign-key references are checked for every row before the batch writes anything.
            SqlForeignKeyEnforcement.ValidateInsertBatch(tables, table, batchedRows);

            // §2 instrumentation (2026-09-16): the table-side envelope for one statement. Its children — encode,
            // index-maint, engine-write, commit, row-locate, hash-index and the arena stages — are stamped deeper,
            // so the delta between this and the sum of them is the table's own glue: lock acquisition, the batch
            // PK probe, the positions array, the cached-row-count update. That residual and the statement-glue
            // residual (dispatch minus its children) are the last unattributed third of a multi-row pass
            // (plan §9 priority 2), and they need different fixes, so they are separated here rather than argued.
            long tableBatchStart = Diagnostics.WritePathProfiler.Stamp();
            if (tableAsTable is not null)
            {
                tableAsTable.InsertBatch(batchedRows);
            }
            else
            {
                table.InsertBatch(batchedRows);
            }
            Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.TableBatch, tableBatchStart);
            insertedCount = batchedRows.Count;
            lastInsertedRow = batchedRows[^1];

            // Table.InsertBatch's critical section leaves the last storage POSITION in the database
            // (Table.CRUD.cs:715), whereas every per-row Insert leaves the row's primary key. Re-point it at
            // the same value the per-row loop would have left, so IDatabase.GetLastInsertRowId() cannot
            // quietly change meaning for this one statement shape. The no-PK case needs nothing — the
            // position is exactly what Insert records there too.
            int pkColIdx = table.PrimaryKeyIndex;
            if (pkColIdx >= 0
                && lastInsertedRow.TryGetValue(table.Columns[pkColIdx], out var pkRowIdVal)
                && pkRowIdVal is not null and not DBNull)
            {
                long? pkRowId = pkRowIdVal switch
                {
                    int i => i,
                    long l => l,
                    _ => null
                };

                if (pkRowId.HasValue)
                {
                    PublishLastInsertRowId(pkRowId.Value);
                }
            }

            if (needsReturning)
            {
                // Same shape as the per-row loop: the copy is taken after the insert, so the defaults the
                // batch core filled into the dictionaries are visible to RETURNING.
                foreach (var row in batchedRows)
                {
                    returningRows!.Add(new Dictionary<string, object>(row, StringComparer.OrdinalIgnoreCase));
                }
            }
        }
        int totalChanged = insertedCount + updatedCount;
        LastChanges = totalChanged;
        _totalChanges += totalChanged;
        if (insertedCount > 0)
        {
            // SQLite compatibility: last_insert_rowid returns the first INTEGER column value
            if (firstIntColIdx >= 0
                && lastInsertedRow!.TryGetValue(table.Columns[firstIntColIdx], out var idVal)
                && idVal is not null and not DBNull)
            {
                PublishLastInsertRowId(Convert.ToInt64(idVal));
            }
            else
            {
                PublishLastInsertRowId(_lastInsertRowId + 1);
            }
        }
        if (needsReturning) _pendingQueryResults = ProjectReturningRows(returningRows!, returningColumns!);

        // §2 instrumentation (2026-09-15): `wal-append` existed in the stage enum with NO writer anywhere in
        // the codebase, which is why a standalone-statement run left most of its per-statement cost
        // unattributed while the storage write measured well under 1 µs. This is the per-statement WAL call
        // on the SQL path.
        long walAppendStart = Diagnostics.WritePathProfiler.Stamp();
        wal?.Log(sqlWithoutReturning);
        Diagnostics.WritePathProfiler.Add(Diagnostics.WritePathProfiler.Stage.WalAppend, walAppendStart);

        if (tsqlIdentityHighWater is { } highWaterFromValues)
        {
            TsqlIdentityInsert.AdvanceCounter(table, tsqlIdentityOrdinal, highWaterFromValues);
        }
    }

    /// <summary>
    /// ✅ NEW: Parses multi-row INSERT VALUES clause.
    /// Handles: (1, 'a'), (2, 'b'), (3, 'c')
    /// Returns list of row value lists.
    /// <para>
    /// Single pass over the statement text. The previous form re-sliced the *remainder* for every tuple
    /// (<c>remaining = remaining[(closeParenIdx + 1)..].Trim()</c>), which copies the whole tail each time:
    /// a 1,000-tuple statement copies roughly 45 MB, and the same total text costs ~100× more copying whether
    /// it arrives as 20 long statements or 200 short ones. Measured cost of that: the SQL multi-row path
    /// spent **47.74 µs/row** against **33.72 µs/row** for the same 20,000 rows in 100-row statements, and
    /// against the direct batch API's **9.3 µs/row** on the same table — i.e. the statement-length cost was
    /// the last large INSERT overhead that was not storage.
    /// </para>
    /// The tuple text is parsed straight out of the statement (<see cref="ParseInsertValues(ReadOnlySpan{char})"/>
    /// takes a span), so nothing is copied per tuple beyond the values themselves.
    /// </summary>
    private static List<List<string>> ParseMultiRowInsertValues(string valuesRest)
    {
        List<List<string>> allRows = [];

        int index = 0;
        int length = valuesRest.Length;

        while (true)
        {
            // Whitespace, then at most ONE separator comma, then whitespace again. This is deliberately as
            // permissive as the previous form and no more: skipping repeated commas here would silently
            // accept malformed input that the old parser used to truncate at.
            while (index < length && char.IsWhiteSpace(valuesRest[index]))
            {
                index++;
            }

            if (index < length && valuesRest[index] == ',')
            {
                index++;

                while (index < length && char.IsWhiteSpace(valuesRest[index]))
                {
                    index++;
                }
            }

            if (index >= length || valuesRest[index] != '(')
            {
                break;
            }

            int closeParenIdx = FindMatchingCloseParen(valuesRest, index);
            if (closeParenIdx < 0)
            {
                throw new InvalidOperationException("Mismatched parentheses in VALUES clause");
            }

            allRows.Add(ParseInsertValues(valuesRest.AsSpan(index + 1, closeParenIdx - index - 1)));

            index = closeParenIdx + 1;
        }

        return allRows;
    }

    /// <summary>
    /// Helper: Find matching closing parenthesis, respecting quoted strings.
    /// <para>
    /// The quote rule is <see cref="SqlLiteralScanner"/>'s: a doubled quote is one quote and does not close the
    /// literal, so a value such as <c>'it''s)'</c> cannot end the tuple early.
    /// </para>
    /// </summary>
    private static int FindMatchingCloseParen(string str, int openParenIdx)
    {
        int depth = 0;
        int i = openParenIdx;
        while (i < str.Length)
        {
            char c = str[i];

            // Skip a whole literal, quotes included.
            if (c == '\'')
            {
                int closing = SqlLiteralScanner.FindClosingQuote(str, i, out _);
                if (closing < 0)
                {
                    return -1; // unterminated literal — the tuple cannot be closed
                }

                i = closing + 1;
                continue;
            }

            // Track parenthesis depth only outside quotes
            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }

            i++;
        }

        return -1; // Unmatched
    }

    /// <summary>
    /// Splits one <c>INSERT … VALUES</c> tuple into its element texts.
    /// <para>
    /// Structural only: each element is returned <b>as written</b>, quotes and all, and
    /// <see cref="SqlParser.ParseValue"/> is the single reader of literal syntax. The two therefore cannot
    /// disagree about escaping, which is what known issue 7 was: the formatter doubled quotes while this
    /// scanner had its own backslash-escape rule, so a bound text value was split at its own comma and shifted
    /// into the neighbouring column.
    /// </para>
    /// <para>
    /// The rules, pinned by <c>InsertValuesParsingTests</c>:
    /// <list type="number">
    /// <item>a comma splits only outside a quoted literal and outside a bracketed literal
    /// (<c>[0.5, 0.25, 0.125]</c> is one <c>VECTOR</c> value — <c>docs/Vectors/TECHNICAL_SPEC.md</c> §7). Quote
    /// scanning is <see cref="SqlLiteralScanner"/>'s single definition: a doubled quote is one quote and does not
    /// close the literal, and a backslash is data;</item>
    /// <item>every element is <c>Trim()</c>ed;</item>
    /// <item>an element is a value when it has any text, and a quoted element is a value even when its content is
    /// empty — <c>(1, '')</c> stores an empty string, as SQLite does. Only a literally absent element is dropped,
    /// so <c>(1,)</c> yields one value while <c>(1, )</c> yields an empty one: a missing literal and an
    /// empty-string literal are different values.</item>
    /// </list>
    /// </para>
    /// </summary>
    private static List<string> ParseInsertValues(ReadOnlySpan<char> valuesStr)
    {
        List<string> values = [];

        int index = 0;
        int length = valuesStr.Length;

        while (index < length)
        {
            int elementStart = index;
            int bracketDepth = 0;
            int parenDepth = 0;
            int literalCount = 0;

            // One pass over the element: whole literals are skipped (a comma inside one is text), a bracketed
            // literal stays in one piece, and the first top-level comma ends the element.
            while (index < length)
            {
                char c = valuesStr[index];

                if (c == '\'')
                {
                    int closing = SqlLiteralScanner.FindClosingQuote(valuesStr, index, out _);
                    if (closing < 0)
                    {
                        // Unterminated literal: the rest of the tuple belongs to this element. The text is still
                        // passed on as written, so nothing is silently truncated here.
                        literalCount++;
                        index = length;
                        break;
                    }

                    literalCount++;
                    index = closing + 1;
                    continue;
                }

                if (c == '[')
                {
                    bracketDepth++;
                }
                else if (c == ']' && bracketDepth > 0)
                {
                    bracketDepth--;
                }
                else if (c == '(')
                {
                    parenDepth++;
                }
                else if (c == ')' && parenDepth > 0)
                {
                    parenDepth--;
                }
                else if (c == ',' && bracketDepth == 0 && parenDepth == 0)
                {
                    break;
                }

                index++;
            }

            bool terminatedByComma = index < length;
            var element = valuesStr[elementStart..index];

            // A quoted element IS a value even when its content is empty: `(1, '')` stores an empty string in
            // SQLite and must here too. Only a literally absent element is dropped, so `(1,)` yields one value
            // while `(1, )` still yields an empty one — a missing literal and an empty-string literal are
            // different values. (The previous rule suppressed a *trailing* `''` as well, which made a bound
            // empty string silently NULL — known issue 7's second half; InsertValuesParsingTests pinned it.)
            bool hasValue = literalCount > 0 || element.Length > 0;

            if (hasValue || terminatedByComma)
            {
                values.Add(element.Trim().ToString());
            }

            if (terminatedByComma)
            {
                index++;    // step over the separating comma
            }
        }

        return values;
    }

    /// <summary>
    /// Executes EXPLAIN statement with modern pattern matching.
    /// ✅ MODERNIZED: Uses switch expressions and modern null handling.
    /// </summary>
    private void ExecuteExplain(string[] parts)
    {
        if (parts.Length < 2 || !string.Equals(parts[1], SelectKeyword, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("EXPLAIN only supports SELECT queries");

        var selectParts = parts.Skip(1).ToArray();
        var sql = string.Join(" ", selectParts);

        // The explained table must exist so a typo still surfaces as an error, exactly as a plain SELECT would.
        var tableName = ExtractMainTableNameFromSql(sql, 0)
            ?? SelectFallbackTableName(selectParts);

        if (!this.tables.ContainsKey(tableName))
            throw new InvalidOperationException(SqlErrors.NoSuchTable(tableName));

        // Issue #569: one versioned, serializable plan row instead of a Console line — the same model the gRPC Explain
        // RPC returns, so a plan explorer can render/compare it without scraping engine internals.
        var plan = QueryPlanExplainer.Explain(sql);
        _pendingQueryResults =
        [
            new Dictionary<string, object>
            {
                ["version"] = plan.Version,
                ["format"] = "json",
                ["plan"] = plan.ToJson()
            }
        ];
    }

    /// <summary>
    /// Handles a PRAGMA statement executed through <c>ExecuteSQL</c>/<c>ExecuteNonQuery</c>. <c>PRAGMA table_info</c>
    /// is answered with rows through <see cref="SqlPragma"/> (the same implementation both storage layouts use);
    /// a pragma this engine does not implement is named in the error instead of being reported as an unknown SQL
    /// statement — the shape issue #546 saw for a pragma single-file storage already supported.
    /// </summary>
    /// <param name="sql">The statement text.</param>
    private void ExecutePragma(string sql)
    {
        if (TryExecuteSchemaPragma(sql, out var rows))
        {
            _pendingQueryResults = rows;
            return;
        }

        var statement = sql.Trim().TrimEnd(';').Trim();
        var remainder = statement.Length > "PRAGMA".Length ? statement["PRAGMA".Length..].Trim() : string.Empty;
        int end = 0;
        while (end < remainder.Length && !char.IsWhiteSpace(remainder[end]) && remainder[end] != '(' && remainder[end] != ';')
        {
            end++;
        }

        var name = end > 0 ? remainder[..end] : remainder;
        throw new NotSupportedException(
            $"PRAGMA {name.ToUpperInvariant()} is not supported. Supported: PRAGMA table_info(name), index_list(table), " +
            "index_info(index) and foreign_key_list(table). " +
            "For schema discovery, IMetadataProvider.GetColumns() reports primary-key, unique, default, " +
            "auto-increment and row-id information.");
    }

    /// <summary>
    /// ✅ NEW: Fallback logic to extract table name when primary method fails.
    /// </summary>
    private static string SelectFallbackTableName(string[] selectParts)
    {
        var fromIdx = IndexOfKeyword(selectParts, SqlConstants.FROM);
        if (fromIdx < 0 || fromIdx + 1 >= selectParts.Length)
            throw new InvalidOperationException("Invalid SELECT query for EXPLAIN");

        return selectParts[fromIdx + 1].TrimEnd(')', ',', ';').Trim('"', '[', ']', '`');
    }

    /// <summary>
    /// Executes SELECT statement (console output version).
    /// NOTE: This method is for interactive/demo use only. Use ExecuteQuery() for production.
    /// Console output is suppressed in CI environments to prevent test log overflow.
    /// </summary>
    private void ExecuteSelect(string sql, string[] parts, bool noEncrypt)
    {
        // Rows are the caller's to read through ExecuteQuery. Printing them here made the library write its
        // own result set to the process's stdout, skipped only when CI/TF_BUILD/GITHUB_ACTIONS was set:
        // measured 2026-12-03, one 100 000-row benchmark phase produced a 10 GB log and the read phase was
        // still adding 49 MB per minute when it was stopped. Pinned by ExecuteSelectConsoleSilenceTests.
        ExecuteSelectQuery(sql, parts, noEncrypt);
    }

    /// <summary>
    /// Executes SELECT statement and returns results.
    /// OPTIMIZED: Removed Console.WriteLine from hot path (5-10% faster in production).
    /// ✅ FIXED: Now handles subqueries in SELECT and FROM clauses correctly by routing to EnhancedSqlParser.
    /// ✅ MODERNIZED: Uses modern C# 15 patterns.
    /// </summary>
#pragma warning disable S1172 // Remove unused method parameter
    /// <summary>
    /// Executes a parameterised <c>SELECT</c> from its TEMPLATE and the parameter dictionary — issue #674, step 1.
    /// Returns <see langword="false"/> for every statement that keeps the binder: the dedicated handlers (sqlite_master,
    /// information_schema, the EXISTS projection, GRAPH_RAG, the PostgreSQL <c>::</c> refusal), a JOIN (the legacy join
    /// executor is the reference), a subquery, a CASE or string-aggregate select item, a positional <c>?</c>,
    /// <c>IN (VALUES (…))</c>, and a statement the strict parser cannot read in full.
    /// </summary>
    /// <param name="templateSql">The statement with its <c>@name</c> / <c>:name</c> placeholders.</param>
    /// <param name="templateParts">The whitespace tokens of <paramref name="templateSql"/>.</param>
    /// <param name="noEncrypt">Whether encryption is bypassed for this read.</param>
    /// <param name="parameters">The parameter dictionary the caller passed.</param>
    /// <param name="rows">The result when this method returns <see langword="true"/>.</param>
    /// <returns><see langword="true"/> when the statement was executed from the template.</returns>
    private bool TryExecuteTypedSelect(
        string templateSql, string[] templateParts, bool noEncrypt,
        Dictionary<string, object?> parameters, out List<Dictionary<string, object>> rows)
    {
        rows = [];

        // The fallbacks that stay on the binder. `?` is the binder's (it numbers the placeholders); IN (VALUES …) and the
        // CASE / string-aggregate select items have their own routing below; a JOIN is the legacy join executor's; a
        // subquery keeps binding (it was excluded when the typed route was introduced).
        if (templateSql.Contains('?', StringComparison.Ordinal)
            || HasValuesInList(templateSql)
            || HasSubqueryStart(templateSql)
            || templateParts.Any(static part =>
                part.Equals("CASE", StringComparison.OrdinalIgnoreCase) ||
                part.StartsWith("GROUP_CONCAT", StringComparison.OrdinalIgnoreCase) ||
                part.StartsWith("STRING_AGG", StringComparison.OrdinalIgnoreCase) ||
                part.Equals("JOIN", StringComparison.OrdinalIgnoreCase) ||
                part.Equals("LEFT", StringComparison.OrdinalIgnoreCase) ||
                part.Equals(RightKeyword, StringComparison.OrdinalIgnoreCase) ||
                part.Equals(InnerKeyword, StringComparison.OrdinalIgnoreCase) ||
                part.Equals("FULL", StringComparison.OrdinalIgnoreCase) ||
                part.Equals(CrossKeyword, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        // The dedicated handlers below own these statements and read the statement text.
        if (JsonTableSourcePattern.IsMatch(templateSql) ||
            templateSql.Contains("sqlite_master", StringComparison.OrdinalIgnoreCase)
            || templateSql.Contains("sqlite_schema", StringComparison.OrdinalIgnoreCase)
            || templateSql.Contains(InformationSchemaSchemaName, StringComparison.OrdinalIgnoreCase)
            || templateSql.Contains("GRAPH_RAG", StringComparison.OrdinalIgnoreCase)
            || FindPostgresCastOperator(templateSql) is not null)
        {
            return false;
        }

        // SQLite has no OFFSET without LIMIT — refused here the same way the bound path refuses it.
        if (OffsetWithoutLimitRegex.IsMatch(templateSql) && !HasLimitKeyword(templateParts))
        {
            throw new ArgumentException(
                "Invalid OFFSET clause: OFFSET requires a LIMIT (SQLite: 'near \"OFFSET\": syntax error'). " +
                "Use 'LIMIT -1 OFFSET n' to skip rows without a row count.");
        }

        SqlNode ast;
        try
        {
            ast = ParseStrictWithEnhancedParser(templateSql);
        }
        catch (SqlSyntaxException)
        {
            // Documented fallback: the parser could not read the template in full, so the statement is bound and the
            // legacy path answers it.
            return false;
        }

        var executor = new AstExecutor(this.tables, noEncrypt, parameters) { ReadsHiddenColumns = _readsHiddenColumns };
        switch (ast)
        {
            case SelectNode selectNode:
                rows = executor.ExecuteSelect(selectNode);
                return true;
            case SetOperationNode setOperationNode:
                rows = executor.ExecuteSetOperation(setOperationNode);
                return true;
            default:
                return false;
        }
    }

    /// <summary>A quoted or bracketed qualified wildcard (<c>"my table".*</c>, <c>[t].*</c>), which the legacy join
    /// projection did not expand: it answered one column named <c>*</c> instead of the source's columns.</summary>
    private static readonly Regex QuotedQualifiedWildcardPattern = new(
        @"(?:""(?:[^""]|"""")+""|\[[^\]]+\]|`[^`]+`)\s*\.\s*\*",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// ANSI SQL syntax the legacy token paths cannot split: a typed literal (<c>DATE '…'</c>, <c>TIME '…'</c>,
    /// <c>TIMESTAMP '…'</c>, <c>N'…'</c>, <c>X'…'</c>) or a function whose arguments are separated by keywords
    /// (<c>SUBSTRING(x FROM …)</c>, <c>TRIM(… FROM …)</c>, <c>POSITION(x IN y)</c>, <c>EXTRACT(field FROM x)</c>).
    /// The legacy path read the keyword <c>FROM</c> inside the call as the table clause; the AST parser reads them.
    /// </summary>
    private static readonly Regex AnsiKeywordSyntaxPattern = new(
        @"\bSUBSTRING\s*\([^)]*\bFROM\b|\bTRIM\s*\([^)]*\bFROM\b|\bPOSITION\s*\([^)]*\bIN\b|\bEXTRACT\s*\(\s*\w+\s+FROM\b|\bIS\s+(?:NOT\s+)?DISTINCT\s+FROM\b|\b(?:DATE|TIME|TIMESTAMP|INTERVAL)\s*'|(?<![A-Za-z0-9_'])[NX]'|\b(?:FROM|JOIN|,)\s*\(\s*VALUES\b|\bLATERAL\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// ANSI expression syntax the AST parser and executor read even without a FROM clause: <c>SIMILAR TO</c>,
    /// <c>INTERVAL</c> literals, and the <c>UNIQUE</c> / <c>ANY</c> / <c>SOME</c> / <c>ALL</c> subquery predicates.
    /// </summary>
    private static readonly Regex AnsiExpressionRoutePattern = new(
        @"\bSIMILAR\s+TO\b|\bINTERVAL\s*'|\bUNIQUE\s*\(\s*(?:SELECT|WITH)\b|\b(?:ANY|SOME|ALL)\s*\(\s*(?:SELECT|WITH)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    /// <summary>Standard SQL paging syntax: <c>OFFSET n ROW[S]</c> and <c>FETCH FIRST|NEXT …</c>, which the AST path reads.</summary>
    private static readonly Regex AnsiPagingRoutePattern = new(
        @"\bFETCH\s+(?:FIRST|NEXT)\b|\bOFFSET\s+\d+\s+ROWS?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    /// <summary>ANSI aggregate extensions read by the AST path: FILTER (WHERE …), LISTAGG/WITHIN GROUP and grouping sets.</summary>
    private static readonly Regex AnsiAggregateExtensionPattern = new(
        @"\bFILTER\s*\(\s*WHERE\b|\bWITHIN\s+GROUP\b|\bLISTAGG\s*\(|\b(?:ROLLUP|CUBE|GROUPING\s+SETS)\s*\(|\bGROUPING\s*\(",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// A call to one of the ANSI SQL/JSON aggregates (issue #958): <c>JSON_ARRAYAGG</c> or <c>JSON_OBJECTAGG</c>,
    /// wherever it sits in the statement. The AST executor evaluates them over the group's rows; the legacy aggregate
    /// path reads five aggregate names and left the statement answering its scanned rows.
    /// </summary>
    private static readonly Regex JsonAnsiAggregatePattern = new(
        @"\b(?:JSON_ARRAYAGG|JSON_OBJECTAGG)\s*\(",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// Table-valued JSON functions in a FROM clause: SQLite's <c>json_each(…)</c> and <c>json_tree(…)</c> (issue #956),
    /// SQL Server's <c>OPENJSON(…)</c> (issue #1029) and the ANSI <c>JSON_TABLE(…)</c> (issue #958), after FROM, JOIN
    /// or a comma. The AST executor reads them; the legacy token paths know only tables.
    /// </summary>
    private static readonly Regex JsonTableSourcePattern = new(
        @"(?:\bFROM\b|\bJOIN\b|,)\s*(?:json_each|json_tree|openjson|json_table)\s*\(",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// A call to one of the string aggregates, wherever it sits in the statement
    /// (<c>COALESCE(group_concat(v, ',' ORDER BY id DESC), '')</c>, issue #949).
    /// </summary>
    private static readonly Regex StringAggregateCallPattern = new(
        @"\b(?:GROUP_CONCAT|STRING_AGG)\s*\(",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private List<Dictionary<string, object>> ExecuteSelectQuery(
        string sql, string[] parts, bool noEncrypt, Dictionary<string, object?>? parameters = null)
#pragma warning restore S1172
    {
        // Issue #674: keep the template (with its `@name` placeholders) and the dictionary, and bind the values into the
        // text only for the paths that still need them (everything below and the documented fallback).
        var templateSql = sql;
        var typedParameters = parameters is { Count: > 0 } ? parameters : null;

        // Issue #674 step 1, completed: a parameterised SELECT this path can read in full executes from the TEMPLATE with
        // the dictionary, so the value never becomes statement text at all and no bound copy of the statement is built.
        // The special handlers below (sqlite_master, information_schema, the EXISTS projection, GRAPH_RAG, the `::`
        // refusal), a JOIN, a subquery, a CASE / string-aggregate select item, a positional `?` and `IN (VALUES (…))`
        // still bind first — those are the documented fallbacks.
        if (typedParameters is not null &&
            TryExecuteTypedSelect(templateSql, parts, noEncrypt, typedParameters, out var typedRows))
        {
            return typedRows;
        }

        if (typedParameters is not null)
        {
            sql = SqlParser.BindParameters(sql, typedParameters);
            parts = SqlLiteralScanner.SplitStatement(sql);
        }

        // SQLite has no OFFSET without LIMIT. Returning the first page instead of failing made a paged read
        // silently repeat page 1 (issue #546): a client asked for rows after the first page and got the first one.
        if (OffsetWithoutLimitRegex.IsMatch(sql) && !HasLimitKeyword(parts))
        {
            throw new ArgumentException(
                "Invalid OFFSET clause: OFFSET requires a LIMIT (SQLite: 'near \"OFFSET\": syntax error'). " +
                "Use 'LIMIT -1 OFFSET n' to skip rows without a row count.");
        }


        // information_schema metadata views — engine-level, so the embedded API, REST, WebSocket and
        // binary protocols all receive the same rows. The ordinal pre-check keeps the SELECT fast
        // path free of regex work for statements that never mention the metadata schema.
        if (sql.Contains(InformationSchemaSchemaName, StringComparison.OrdinalIgnoreCase)
            && InformationSchemaSourceRegex.Match(sql) is { Success: true } informationSchemaMatch)
        {
            return ExecuteInformationSchemaQuery(sql, informationSchemaMatch.Groups["view"].Value);
        }

        // SELECT [NOT] EXISTS (SELECT …) — SQLite's scalar form, and the shape linq2db emits for Any()/Exists().
        // The subquery detector below routes this statement to the AST parser, which reads EXISTS( as a function
        // call and then rejects the * inside it, so it is answered here.
        if (TryExecuteExistsProjection(sql, noEncrypt, out var existsRows))
        {
            return existsRows;
        }

        // ✅ Route GRAPH_RAG queries through EnhancedSqlParser before regex-based parsing
        if (sql.Contains("GRAPH_RAG", StringComparison.OrdinalIgnoreCase))
        {
            var ast = ParseWithEnhancedParser(sql);
            if (ast is SelectNode graphRagNode && graphRagNode.GraphRag is not null)
            {
                return ExecuteGraphRagSelect(graphRagNode);
            }
        }

        // PostgreSQL's cast operator `kind::text`. This engine does not implement it and used to drop everything from
        // the `::` on and run the prefix — a statement with no columns and no rows, and no error (issue #685 row 7).
        // Refused explicitly rather than left to the parser: `::` also looks like a `:name` parameter to the detector
        // below, so the refusal must not depend on that accident.
        if (FindPostgresCastOperator(sql) is int castIndex)
        {
            throw new SqlSyntaxException(
                $"PostgreSQL's `::` cast operator is not supported (position {castIndex}): " +
                $"'{sql[castIndex..]}'. Write CAST(value AS type) instead.",
                sql,
                sql[castIndex..]);
        }

        // ✅ Option A: EF routing guarded for backwards compatibility.
        // Only activate for true un-bound parameter queries or explicit subqueries.
        // Normal/EF-bound queries stay on legacy path to preserve join/CRUD behavior.
        // CRITICAL FIX: Must detect actual parameters, not @ symbols in string literals (e.g., 'test@example.com')
        // CRITICAL FIX: Must detect actual subqueries (SELECT in parens), not function calls like UNIXEPOCH(...)
        bool hasActualParameters = HasActualParameters(sql);
        bool hasSubquery = HasSubqueryStart(sql);

        // A set operation (UNION / UNION ALL / INTERSECT / EXCEPT) has its own AST executor, ExecuteSetOperation, and the
        // legacy single-table path below must not see it: it read the whole statement as one SELECT over the first table
        // it named and handed "id = 1 UNION SELECT id FROM t WHERE id = 2" to the table as a WHERE clause. Measured
        // 2026-12-15 against a three-row table, `SELECT id FROM t WHERE id = 1 UNION SELECT id FROM t WHERE id = 2`
        // returned one row in directory mode and zero rows in single-file mode, and INTERSECT/EXCEPT did the same — the
        // statements the SQL support matrix listed as supported. (RequiresEnhancedParser names set operations too, but
        // nothing called it.)
        bool hasSetOperation = HasTopLevelSetOperation(sql);

        // A select list only the AST path answers: CASE (row 4) and the string aggregates (row 5). The legacy path knows
        // five aggregate names and nothing else, so it answered `group_concat(...)` with the raw rows and `CASE …` with
        // every column of the table. Without a FROM a string aggregate runs over the single row such a SELECT has,
        // which the literal path answers (the AST path reads only a column inside one).
        bool hasFrom = IndexOfKeyword(parts, SqlConstants.FROM) >= 0;
        // CASE is a word anywhere in a token: SUM(CASE … or (CASE … went to the legacy paths, which do not read it.
        bool hasAstOnlySelectItem = parts.Any(part =>
            CaseKeywordPattern.IsMatch(part) ||
            (hasFrom && part.StartsWith("GROUP_CONCAT", StringComparison.OrdinalIgnoreCase)) ||
            (hasFrom && part.StartsWith("STRING_AGG", StringComparison.OrdinalIgnoreCase)));

        // ANSI SQL syntax the legacy token paths cannot split (typed literals, SUBSTRING … FROM, TRIM … FROM,
        // POSITION … IN, EXTRACT … FROM): the AST parser and evaluator read them, while the legacy path read the
        // keyword FROM inside the call as the table clause.
        hasAstOnlySelectItem |= hasFrom && AnsiKeywordSyntaxPattern.IsMatch(sql);

        // Issue #949: a string aggregate nested inside an expression — EF Core 11's
        // COALESCE(group_concat("p"."Title", ', ' ORDER BY "p"."Id" DESC), '') — is not a token that starts with the
        // aggregate's name, so it reached the legacy aggregate path, which reads five aggregate names and refused the
        // whole item ("Select item is not supported"). Any statement calling the string aggregates goes to the AST
        // path, which evaluates the expression over the group.
        hasAstOnlySelectItem |= hasFrom && StringAggregateCallPattern.IsMatch(sql);
        hasAstOnlySelectItem |= hasFrom && QuotedQualifiedWildcardPattern.IsMatch(sql);

        // Issue #958: the ANSI JSON aggregates are evaluated by the AST executor over a group's rows — a plain table
        // source and a GROUP BY one alike — so a statement calling them takes the AST path.
        hasAstOnlySelectItem |= hasFrom && JsonAnsiAggregatePattern.IsMatch(sql);
        hasAstOnlySelectItem |= AnsiExpressionRoutePattern.IsMatch(sql);
        hasAstOnlySelectItem |= AnsiPagingRoutePattern.IsMatch(sql);
        hasAstOnlySelectItem |= AnsiAggregateExtensionPattern.IsMatch(sql);

        // Issue #956: a table-valued JSON function (json_each/json_tree) in FROM is a source only the AST executor
        // reads — its arguments are expressions evaluated per row — so the statement takes the AST path, joins included.
        bool hasJsonTableSource = hasFrom && JsonTableSourcePattern.IsMatch(sql);

        // ✅ Backwards-compatible routing: JOIN queries stay on the legacy path (the join executor is the reference
        // implementation for aliases, outer-join null templates and expression ON clauses).
        var hasJoin = parts.Any(p =>
            p.Equals("JOIN", StringComparison.OrdinalIgnoreCase) ||
            p.Equals("LEFT", StringComparison.OrdinalIgnoreCase) ||
            p.Equals(RightKeyword, StringComparison.OrdinalIgnoreCase) ||
            p.Equals(InnerKeyword, StringComparison.OrdinalIgnoreCase) ||
            p.Equals("FULL", StringComparison.OrdinalIgnoreCase) ||
            p.Equals(CrossKeyword, StringComparison.OrdinalIgnoreCase));

        // A comma join (`FROM a, b`) is a join without a condition. It carries no JOIN word for the check above, so the
        // legacy single-table path read only the first table and silently answered its rows.
        hasJoin |= !hasJoin && HasCommaJoinInFromClause(sql);

        // A JOIN that aggregates or groups goes to the AST path, which joins, groups and aggregates in one tree. The legacy
        // join executor has no aggregation: SELECT COUNT(*) FROM a JOIN b ON ... answered one NULL per joined row, and
        // GROUP BY and HAVING were ignored.
        bool hasJoinAggregation = hasJoin &&
            (IndexOfKeyword(parts, GroupKeyword) >= 0 || IndexOfKeyword(parts, HavingKeyword) >= 0 || HasAggregateCall(sql));

        // total() is an aggregate only the AST path knows: the legacy aggregate path reads five names, so a select list
        // holding total(x) came back as the scanned rows. Without a FROM there is no table for that path to read.
        hasAstOnlySelectItem |= IndexOfKeyword(parts, SqlConstants.FROM) >= 0 &&
            parts.Any(static part => part.StartsWith("TOTAL(", StringComparison.OrdinalIgnoreCase));

        // A window function (… OVER (…), … OVER w) is evaluated by the AST path alone: the legacy paths answered the
        // plain column for ROW_NUMBER() OVER (…), and refused SUM(x) OVER (…).
        hasAstOnlySelectItem |= parts.Any(static part =>
            part.Equals("OVER", StringComparison.OrdinalIgnoreCase) ||
            part.StartsWith("OVER(", StringComparison.OrdinalIgnoreCase) ||
            part.Contains(")OVER", StringComparison.OrdinalIgnoreCase));

        // Issue #674 step 1: a parameterised SELECT that is not a JOIN is evaluated from the TEMPLATE with the
        // dictionary, so no value ever becomes parser input. A statement the parser cannot read falls back to the
        // rendered text below (the documented fallback), and a JOIN keeps the legacy path. A positional `?` also keeps
        // the binder: the evaluator resolves parameters by name, and the binder is what numbers the placeholders.
        bool typedByParameters = typedParameters is not null &&
                                 !hasJoin && !hasSubquery && !hasAstOnlySelectItem && !hasJsonTableSource &&
                                 !templateSql.Contains('?', StringComparison.Ordinal) &&
                                 !HasValuesInList(templateSql);

        if (hasActualParameters || hasSubquery || hasAstOnlySelectItem || typedByParameters || hasSetOperation ||
            hasJoinAggregation || hasJsonTableSource)
        {
            var parseText = typedByParameters ? templateSql : sql;
            SqlNode? ast = null;
            var typedParseFailed = false;
            try
            {
                // Strict: this path executes the tree the parser returns, so anything the parser could not read in
                // full must be refused instead of being dropped (issue #685). The lenient overload stays for callers
                // that fall back to another strategy when the AST is unusable.
                ast = ParseStrictWithEnhancedParser(parseText);
            }
            catch (SqlSyntaxException) when (typedByParameters)
            {
                typedParseFailed = true;
            }

            // The enhanced parser reads a positional `?` but not a named `@name` in an expression, so a typed parse of a
            // template that holds one always fails. For a set operation the fall-through reached the legacy single-table
            // path, which ignores everything after the first arm's WHERE clause — measured 2026-12-15:
            // `SELECT id FROM t WHERE grp = @g UNION SELECT id FROM t WHERE id = 3` answered the first arm's row only.
            // The bound statement is a literal string and holds no syntax, so it is parsed and executed as the set
            // operation it is.
            if (typedParseFailed && hasSetOperation)
            {
                ast = ParseStrictWithEnhancedParser(sql);
                typedParseFailed = false;
            }

            if (!typedParseFailed && ast is not null)
            {
                if (ast is SelectNode selectNode)
                {
                    var executor = new AstExecutor(this.tables, noEncrypt, typedByParameters ? typedParameters : null) { ReadsHiddenColumns = _readsHiddenColumns };
                    return executor.ExecuteSelect(selectNode);
                }

                if (ast is SetOperationNode setOperationNode)
                {
                    var executor = new AstExecutor(this.tables, noEncrypt, typedByParameters ? typedParameters : null) { ReadsHiddenColumns = _readsHiddenColumns };
                    return executor.ExecuteSetOperation(setOperationNode);
                }

                throw new SqlSyntaxException(
                    $"Parsed statement is a {ast.GetType().Name}, not a query this path can run: {parseText}",
                    parseText);
            }
        }

        // Extract table name
        var tableName = ExtractMainTableNameFromSql(sql, 0);

        // Preserve backward-compatible JOIN behavior via legacy JoinExecutor path.
        if (hasJoin)
        {
            // SQLite's "no such column" (AstExecutor.ColumnScope): the join executor read a name no table has as NULL,
            // so `ON t.a = u.xs` joined nothing. A statement the AST parser cannot read in full is left unchecked.
            var joinParser = new EnhancedSqlParser(SqlDialectFactory.Default);
            if (joinParser.Parse(sql) is SelectNode joinSelect && !joinParser.HasErrors)
            {
                new AstExecutor(this.tables, noEncrypt) { ReadsHiddenColumns = _readsHiddenColumns }.ThrowIfUnknownColumn(joinSelect);
            }

            return ExecuteJoinQueryDirect(sql);
        }

        var selectClause = string.Join(" ", parts.Skip(1).TakeWhile(p => !p.Equals(SqlConstants.FROM, StringComparison.OrdinalIgnoreCase)));

        // A SELECT without FROM is answered before the aggregate routing below, which reads a table: an aggregate in
        // one (SELECT count(*), SELECT sum(2)) returned no row, or failed for a lone COUNT(*), where SQLite answers
        // over the single row such a SELECT has.
        var fromIdx = IndexOfKeyword(parts, SqlConstants.FROM);
        if (fromIdx < 0)
        {
            return ExecuteSelectLiteralQuery(selectClause);
        }

        // SQLite's "no such column", before any of the paths below reads a row (SqlParser.ColumnScope).
        if (!parts[fromIdx + 1].StartsWith('(') && this.tables.TryGetValue(tableName, out var scopeTable))
        {
            // A double-quoted name the table cannot resolve is SQLite's string literal (SqlParser.DoubleQuotedNames).
            var quoted = QuoteSelectStringLiterals(sql, parts, fromIdx, selectClause, tableName, scopeTable);
            if (!ReferenceEquals(quoted, sql))
            {
                sql = quoted;
                parts = SqlLiteralScanner.SplitStatement(sql);
                selectClause = string.Join(" ", parts.Skip(1).TakeWhile(p => !p.Equals(SqlConstants.FROM, StringComparison.OrdinalIgnoreCase)));
                fromIdx = IndexOfKeyword(parts, SqlConstants.FROM);
            }

            ThrowIfSelectNamesUnknownColumn(parts, fromIdx, selectClause, tableName, scopeTable);
        }

        // Check for aggregate functions (case-insensitive, without a ToUpperInvariant allocation)
        // The COUNT(*) shortcut only applies when the select list *is* one COUNT(*) item: it answered a bare count and
        // ignored everything around it, so `SELECT author_id, COUNT(*) AS n, AVG(price) … GROUP BY author_id` came
        // back as a single `cnt` column with one row.
        // The search for an aggregate call skips string literals: `SELECT id, 'sum(' || name` held no aggregate and was
        // answered by the aggregate path as one row.
        var selectCode = selectClause.Contains('\'') ? StringLiteralPattern.Replace(selectClause, "''") : selectClause;
        // The COUNT(*) shortcut counts the whole table: with GROUP BY (or HAVING) it answered one total where SQLite
        // answers one count per group.
        if (IsSingleCountStarProjection(selectClause) &&
            IndexOfKeyword(parts, GroupKeyword) < 0 && IndexOfKeyword(parts, HavingKeyword) < 0)
            return ExecuteCountStar(selectClause, parts);
        else if (selectCode.Contains("COUNT(", StringComparison.OrdinalIgnoreCase) ||
                 selectCode.Contains("SUM(", StringComparison.OrdinalIgnoreCase) ||
                 selectCode.Contains("AVG(", StringComparison.OrdinalIgnoreCase) ||
                 // total() inside an expression (typeof(total(n))) was not routed: only a bare item starting with
                 // TOTAL( went to the AST path, so the statement came back as the scanned rows.
                 selectCode.Contains("TOTAL(", StringComparison.OrdinalIgnoreCase) ||
                 HasMinMaxAggregate(selectCode) ||
                 GroupsWithoutAggregateItems(parts, fromIdx, selectCode))
            return ExecuteAggregateQuery(selectClause, parts);

        // ✅ Handle derived tables (subqueries in FROM): the first token after FROM is "(".
        // PERF: inline check — the previous fromParts (Skip + TakeWhile + ToUpper + ToArray)
        // allocated per query on the legacy SELECT path.
        if (fromIdx + 1 < parts.Length && parts[fromIdx + 1].StartsWith('('))
        {
            return HandleDerivedTable(sql, noEncrypt);
        }

        var whereIdx = IndexOfKeyword(parts, SqlConstants.WHERE);
        var orderIdx = IndexOfKeyword(parts, SqlConstants.ORDER);
        var limitIdx = IndexOfKeyword(parts, SqlConstants.LIMIT);

        string? whereStr = ExtractWhereClause(parts, whereIdx);

        // Issue #977 (outside review E.4): a predicate that stops in the middle (`WHERE n > 15 OR`, `WHERE (n > 15`)
        // is SQLite's "incomplete input" error, not a filter to run as far as it can be read.
        SqlPredicateSyntax.ThrowIfIncomplete(whereStr);

        string? orderBy = null;
        bool asc = true;
        if (orderIdx > 0 && parts.Length > orderIdx + 2 && parts[orderIdx + 1].Equals(SqlConstants.BY, StringComparison.OrdinalIgnoreCase))
        {
            orderBy = parts[orderIdx + 2];
            asc = parts.Length <= orderIdx + 3 || !parts[orderIdx + 3].Equals(SqlConstants.DESC, StringComparison.OrdinalIgnoreCase);

            // Resolve column position (1-based) to column name: ORDER BY 2 → ORDER BY name
            if (int.TryParse(orderBy, out var ordinalPosition) && ordinalPosition >= 1)
            {
                var selectColumns = selectClause
                    .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .Select(c =>
                    {
                        // Handle aliases: "col AS alias" → use alias
                        var aliasIdx = c.IndexOf(" AS ", StringComparison.OrdinalIgnoreCase);
                        if (aliasIdx >= 0)
                            return c[(aliasIdx + 4)..].Trim();

                        // Handle table.column → use column
                        var dotIdx = c.LastIndexOf('.');
                        if (dotIdx >= 0)
                            return c[(dotIdx + 1)..].Trim();

                        return c.Trim();
                    })
                    .ToArray();

                if (ordinalPosition <= selectColumns.Length)
                {
                    orderBy = selectColumns[ordinalPosition - 1];
                }
            }
        }

        (int? limit, int? offset) = ParseLimitClause(parts, limitIdx);

        // The whole ORDER BY list as SQLite reads it — every key with its direction, expressions, aliases, ordinals,
        // COLLATE and NULLS FIRST/LAST. The token-based `orderBy` above sees only the first key, so `ORDER BY grp, name`
        // came back unsorted. A list SqlOrderBy cannot read (vec_distance_* keeps its vector-index route below) leaves
        // the previous handling in place.
        var orderTermCount = (limitIdx > orderIdx ? limitIdx : parts.Length) - orderIdx - 2;
        var orderTerms = orderIdx > 0 && parts.Length > orderIdx + 2 &&
                         parts[orderIdx + 1].Equals(SqlConstants.BY, StringComparison.OrdinalIgnoreCase)
            ? SqlOrderBy.TryParse(string.Join(" ", parts.Skip(orderIdx + 2).Take(orderTermCount)), selectClause)
            : null;

        if (!this.tables.ContainsKey(tableName))
        {
            // Issue #580 gap 1: a registered view is not in the table dictionary. Expand it as a derived table —
            // SQLite's FROM (subquery) form, which this parser already executes — so SELECT … FROM <view> works.
            if (TryGetView(tableName) is { } viewDefinition)
            {
                // The view's own rowid names are resolved against its tables as the statement runs (a table it reads
                // may be created after the view), so `CREATE VIEW v AS SELECT rowid AS r …` reads the rowid column.
                var derived = RewriteViewFromAsDerived(
                    sql, tableName, ResolveRowIdNames(viewDefinition.SelectQuery, this.tables), viewDefinition.Columns);
                _readsHiddenColumns |= MentionsHiddenColumn(derived);
                return HandleDerivedTable(derived, noEncrypt);
            }

            throw new InvalidOperationException(SqlErrors.NoSuchTable(tableName));
        }

        TrackColumnUsage(tableName, whereStr);

        // Phase 5.4: Detect ORDER BY vec_distance_*(col, query) LIMIT k → route to vector index.
        // The scan below stays the answer whenever the index cannot reproduce it exactly; see
        // TryExecuteVectorOptimized for the two cases it refuses.
        if (limit.HasValue && limit.Value > 0 && VectorQueryOptimizer is not null)
        {
            var vectorResult = TryExecuteVectorOptimized(
                sql, selectClause, tableName, whereStr, orderBy, asc, limit.Value, noEncrypt);

            if (vectorResult is not null)
                return vectorResult;
        }

        // ✅ AUTO-ROWID: When the user explicitly references _rowid in the SELECT clause,
        // use SelectIncludingRowId() so the hidden column is included in results.
        // Otherwise, regular Select() strips _rowid for the SQLite-style hidden column behavior.
        var tableObj = this.tables[tableName];

        // A predicate no evaluator can answer must be refused here, once, instead of depending on which scan path
        // runs: a table has several (encrypted, plaintext, fixed-width, struct, page-based), and the per-row refusal
        // was reachable through some of them only — the others matched nothing and reported an empty result set as if
        // the filter had worked. Evaluating against an all-NULL probe row answers "supported" (any value) or raises.
        EnsureWhereClauseIsEvaluable(tableObj, whereStr);

        // A hidden column named anywhere (the select list, WHERE, ORDER BY) is read; those the select list does not
        // name are taken out again after the projection, so SELECT * stays without them.
        bool requestsRowId = MentionsHiddenColumn(sql);

        var scanOrderBy = orderTerms is null ? orderBy : null;
        List<Dictionary<string, object>> results;

        // Issue #932: a range predicate on a covering index whose INCLUDE columns answer the whole select list is
        // answered from the index entries — no storage row is read. Anything this route does not own (a non-covered
        // select list, ORDER BY, DISTINCT, a hidden column, a non-range predicate) falls through to the scan below with
        // identical results.
        if (!requestsRowId &&
            orderTerms is null &&
            !StartsWithDistinct(selectClause.Trim()) &&
            tableObj is Table coveringTable &&
            TryParseBareSelectColumns(selectClause, out var coveredColumns) &&
            coveringTable.TrySelectCoveredRangeScan(whereStr, coveredColumns, out var coveredResults))
        {
            results = coveredResults;
        }
        else if (!requestsRowId &&
            whereStr is not null &&
            tableObj is Table jsonIndexTable &&
            jsonIndexTable.HasJsonPathIndex &&
            JsonPathPredicate.MentionsJsonPath(whereStr) &&
            JsonPathPredicate.TryFindInStatement(sql, null, out var jsonColumn, out var jsonPath, out var jsonConstant) &&
            jsonIndexTable.TrySelectJsonPathCandidates(jsonColumn, jsonPath, jsonConstant, out var jsonCandidates))
        {
            // Issue #957: the WHERE's JSON path equality is answered from the declared JSON path index on exactly that
            // column and path. The index gives the candidates; the WHERE is then evaluated over them exactly as over
            // the scan (`MatchesWhere`), so the answer cannot differ from a scan's.
            results = jsonCandidates.FindAll(row => jsonIndexTable.MatchesWhere(row, whereStr));
        }
        else
        {
            results = requestsRowId
                ? tableObj switch
                {
                    Table tableWithRowId when tableWithRowId.HasInternalRowId =>
                        tableWithRowId.SelectIncludingRowId(whereStr, scanOrderBy, asc, noEncrypt),
                    SingleFileTable singleFileTable =>
                        singleFileTable.SelectIncludingRowId(whereStr, scanOrderBy, asc, noEncrypt),
                    _ => tableObj.Select(whereStr, scanOrderBy, asc, noEncrypt),
                }
                : tableObj.Select(whereStr, scanOrderBy, asc, noEncrypt);
        }

        // Sorted here, before OFFSET/LIMIT, with SQLite's comparison: NULLs first ascending, BINARY text unless a
        // COLLATE or the column's declared collation says otherwise. The scan's own sort compared text with the
        // machine's culture.
        if (orderTerms is not null)
        {
            results = SqlOrderBy.Sort(results, orderTerms, tableObj);
        }

        // SELECT DISTINCT compares the projected rows, so the duplicates are removed after the projection, and LIMIT and
        // OFFSET count the rows that remain. The word was skipped and nothing removed: SELECT DISTINCT aid FROM b returned
        // every row's aid.
        var distinct = StartsWithDistinct(selectClause.Trim());

        // Apply limit and offset
        if (!distinct && offset.HasValue && offset.Value > 0)
            results = [.. results.Skip(offset.Value)]; // ✅ C# 15: Collection expression with spread

        // LIMIT 0 returns no rows, as in SQLite; up to 2.1.4 it returned every row.
        if (!distinct && limit.HasValue && limit.Value >= 0)
            results = [.. results.Take(limit.Value)];

        // Deduplicate by primary key
        results = ((this.tables[tableName] as Table)?.DeduplicateByPrimaryKey(results)) ?? results;

        // The SELECT list is a projection, not a hint: SQLite returns exactly the listed columns, in the listed
        // order, under the listed names. Returning the whole row instead (table order, aliases ignored) made every
        // ordinal-based consumer read the wrong values — linq2db mapped a TEXT column as an INT and failed with
        // "The input string 'Test User' was not in a correct format", and `SELECT body` returned `id` as well.
        results = ApplySelectListToRows(results, selectClause);
        if (requestsRowId)
        {
            RemoveUnnamedHiddenColumns(results, selectClause);
        }

        if (distinct)
        {
            results = RemoveDuplicateRows(results, ColumnCollationReader(this.tables[tableName]));
            if (offset is > 0)
                results = [.. results.Skip(offset.Value)];
            if (limit is >= 0)
                results = [.. results.Take(limit.Value)];
        }

        return results;
    }

    /// <summary>
    /// Raises when <paramref name="where"/> is a predicate no table evaluator can answer.
    /// </summary>
    /// <param name="table">The table the statement reads.</param>
    /// <param name="where">The WHERE text, or <see langword="null"/>.</param>
    /// <remarks>
    /// The predicate is evaluated once against a row of NULLs: every supported form answers <see langword="false"/>
    /// (or <see langword="true"/> for an unnegated <c>IS NULL</c>) for NULL operands, while an unsupported form
    /// (<c>MATCH (x) AGAINST (y)</c>, an unknown keyword operator) raises from the evaluator itself. That makes the
    /// refusal independent of the data and of the scan path, and costs one evaluation per statement.
    /// </remarks>
    /// <summary>Whether a name is one of SQLite's pseudo-columns for the rowid (<c>rowid</c>, <c>oid</c>, <c>_rowid_</c>).</summary>
    private static bool IsPseudoColumnName(string name) =>
        name.Equals("rowid", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("_rowid", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("oid", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("_rowid_", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a token is a literal keyword a simple-plan WHERE may carry in the column slot (<c>NULL = id</c>).</summary>
    private static bool IsSqlValueKeyword(string name) =>
        name.Equals("NULL", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("TRUE", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("FALSE", StringComparison.OrdinalIgnoreCase);

    private static void EnsureWhereClauseIsEvaluable(ITable table, string? where)
    {
        if (string.IsNullOrWhiteSpace(where))
        {
            return;
        }

        // SQLite refuses a WHERE on a column the table does not have ("no such column: xs"); the scan paths answered
        // no rows instead, which is indistinguishable from a filter that simply matched nothing.
        foreach (var (qualifier, name) in SqlScalarExpression.ConditionColumnReferences(where))
        {
            if (IsPseudoColumnName(name) ||
                TryEvaluateCurrentTimeKeyword(name, out _) ||
                table.Columns.Any(column => column.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            throw new InvalidOperationException(
                $"no such column: {(qualifier is null ? name : $"{qualifier}.{name}")}");
        }

        var probeRow = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in table.Columns)
        {
            probeRow[column] = DBNull.Value;
        }

        _ = table.MatchesPredicate(probeRow, where);
    }

    /// <summary>
    /// Answers <c>SELECT [NOT] EXISTS (SELECT …)</c>, SQLite's scalar form — <b>1</b> when the inner query returns
    /// any row, <b>0</b> otherwise. It is what linq2db's SQLite dialect emits for <c>Any()</c> and
    /// <c>Exists()</c>.
    /// <para>
    /// The legacy path never reached an executor for this shape: the statement's <c>SELECT</c>-inside-parentheses
    /// routed it to the AST parser, which parsed <c>EXISTS(</c> as a function call and failed on the <c>*</c>
    /// ("Unexpected trailing content: *"). A trailing <c>FROM</c> is refused here so the projected per-row form
    /// still takes its own path rather than being answered as a constant.
    /// </para>
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="noEncrypt">Whether to bypass encryption for this query.</param>
    /// <param name="rows">The single-row result, when the statement is of this form.</param>
    /// <returns><c>true</c> when the statement was answered here.</returns>
    private bool TryExecuteExistsProjection(string sql, bool noEncrypt, out List<Dictionary<string, object>> rows)
    {
        rows = [];

        var text = sql.AsSpan().TrimStart();
        if (!text.StartsWith(SelectKeyword, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var rest = text[SelectKeyword.Length..].TrimStart();

        bool negated = false;
        if (rest.StartsWith("NOT", StringComparison.OrdinalIgnoreCase) &&
            rest.Length > "NOT".Length && char.IsWhiteSpace(rest["NOT".Length]))
        {
            negated = true;
            rest = rest["NOT".Length..].TrimStart();
        }

        if (!rest.StartsWith("EXISTS", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var afterExists = rest["EXISTS".Length..].TrimStart();
        if (afterExists.Length == 0 || afterExists[0] != '(')
        {
            return false;
        }

        int depth = 0;
        int close = -1;
        for (int i = 0; i < afterExists.Length; i++)
        {
            if (afterExists[i] == '(')
            {
                depth++;
            }
            else if (afterExists[i] == ')' && --depth == 0)
            {
                close = i;
                break;
            }
        }

        if (close < 0)
        {
            return false;
        }

        var remainder = afterExists[(close + 1)..].Trim();
        if (!remainder.IsEmpty && remainder.Contains("FROM", StringComparison.OrdinalIgnoreCase))
        {
            return false;   // projected over a table — not the scalar form this path answers
        }

        var innerSql = afterExists[1..close].Trim().ToString();
        if (innerSql.Length == 0)
        {
            return false;
        }

        var innerParts = innerSql.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var innerRows = ExecuteSelectQuery(innerSql, innerParts, noEncrypt);

        bool exists = innerRows.Count > 0;
        if (negated)
        {
            exists = !exists;
        }

        string columnName;
        if (remainder.IsEmpty)
        {
            columnName = "exists";
        }
        else
        {
            var aliasExpression = remainder.StartsWith("AS", StringComparison.OrdinalIgnoreCase)
                ? remainder["AS".Length..].Trim()
                : remainder;
            columnName = SqlIdentifierScanner.IdentifierText(aliasExpression);
        }

        rows = [new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase) { [columnName] = exists ? 1L : 0L }];
        return true;
    }

    /// <summary>
    /// Projects a row set onto the statement's SELECT list — the SQL semantics an ADO.NET consumer relies on,
    /// because it maps columns by ordinal.
    /// <para>
    /// Only plain column references (optionally qualified and/or aliased) are projected here. A wildcard
    /// (<c>*</c>, <c>t.*</c>) already asks for the whole row, and an expression needs the evaluator the JOIN path
    /// uses, so those rows are returned untouched rather than with a column of NULLs.
    /// </para>
    /// </summary>
    /// <param name="rows">The scanned rows, keyed by table column name.</param>
    /// <param name="selectClause">The text between SELECT and FROM.</param>
    /// <returns>The projected rows.</returns>
    private static List<Dictionary<string, object>> ApplySelectListToRows(
        List<Dictionary<string, object>> rows,
        string selectClause)
    {
        if (rows.Count == 0 || string.IsNullOrWhiteSpace(selectClause))
        {
            return rows;
        }

        var clause = selectClause.Trim();
        if (clause.StartsWith(DistinctKeyword, StringComparison.OrdinalIgnoreCase))
        {
            clause = clause[DistinctKeyword.Length..].Trim();
        }

        // SELECT * is the whole row already — skip the split and the per-item expression scan
        // (2026-12-17, READ allocation probe: this ran on every point lookup).
        if (clause == "*")
        {
            return rows;
        }

        var items = SqlInPredicate.SplitTopLevelComma(clause);
        if (items.Count > 1 && items.Exists(static item => item.Trim() == "*"))
        {
            // `*` beside other items (`SELECT *, id`, `SELECT id, *`) is each of the row's columns in its place. The list
            // was read as the whole-row form, so the other items were dropped.
            if (ExpandStar(items, rows[0]) is not { } expanded)
            {
                return rows;
            }

            items = expanded;
            clause = string.Join(", ", items);
        }

        return ClassifySelectItems(items) switch
        {
            SelectListShape.WholeRow => rows,    // whole-row form — nothing to project
            SelectListShape.WithExpressions => ProjectSelectListWithExpressions(rows, items),
            _ => ProjectColumns(rows, clause),
        };
    }

    /// <summary>What a SELECT list asks of the scanned rows (<see cref="ApplySelectListToRows"/>).</summary>
    private enum SelectListShape
    {
        /// <summary>Plain column references only.</summary>
        Columns,

        /// <summary>At least one computed item.</summary>
        WithExpressions,

        /// <summary>An empty item or a wildcard: the row as scanned.</summary>
        WholeRow,
    }

    /// <summary>Classifies a SELECT list's items for <see cref="ApplySelectListToRows"/>.</summary>
    /// <param name="items">The SELECT-list items.</param>
    private static SelectListShape ClassifySelectItems(List<string> items)
    {
        bool hasExpression = false;
        foreach (var item in items)
        {
            var text = item.Trim();
            if (text.Length == 0 || text == "*" || text.EndsWith(".*", StringComparison.Ordinal))
            {
                return SelectListShape.WholeRow;
            }

            // CURRENT_TIMESTAMP, CURRENT_DATE and CURRENT_TIME are expressions with none of these characters: read as
            // columns they were "no such column: current_timestamp" whenever the statement had a FROM.
            hasExpression |= text.AsSpan().IndexOfAny("()'+-/%|=<>~*&|") >= 0 || IsCurrentTimeKeyword(text);
        }

        return hasExpression ? SelectListShape.WithExpressions : SelectListShape.Columns;
    }

    /// <summary>
    /// A SELECT list with each bare <c>*</c> replaced by the row's columns, in order. Null when a column name is not a
    /// plain identifier, which the list could not name back, or when a <c>t.*</c> item is present.
    /// </summary>
    /// <param name="items">The SELECT-list items.</param>
    /// <param name="sampleRow">A scanned row: its keys are the table's columns.</param>
    private static List<string>? ExpandStar(List<string> items, Dictionary<string, object> sampleRow)
    {
        var columns = sampleRow.Keys
            .Where(static key => !key.Contains('.', StringComparison.Ordinal) && !Constants.PersistenceConstants.IsHiddenInternalColumnName(key))
            .ToList();
        if (columns.Count == 0 || !columns.TrueForAll(IsPlainIdentifier) ||
            items.Exists(static item => item.Trim().EndsWith(".*", StringComparison.Ordinal)))
        {
            return null;
        }

        return [.. items.SelectMany(item => item.Trim() == "*" ? columns : [item])];

        static bool IsPlainIdentifier(string name) =>
            name.Length > 0 && (char.IsLetter(name[0]) || name[0] == '_') &&
            name.All(static c => char.IsLetterOrDigit(c) || c == '_');
    }

    /// <summary>
    /// Projects one plain, unqualified SELECT column over the rows a simple point lookup returned: the
    /// <c>SELECT id FROM t WHERE id = @p</c> shape. Mirrors <see cref="ProjectColumns"/> for a single bare
    /// identifier — output key = the identifier as written, value = <see cref="FindValue"/> (NULL → DBNull), a
    /// column the row does not have throws "no such column: x", result dictionary is OrdinalIgnoreCase with
    /// capacity 1 — without the per-call select-list parse: <see cref="ProjectColumns"/> parsed the clause on
    /// every single-column read (session 133 probe, baseline vs this route: <c>SELECT id</c> 5.73 µs and
    /// 2,916 B per read -> 4.41 µs and 1,158 B; <c>SELECT *</c> 4.45 µs and 972 B -> 4.26 µs and 854 B). The
    /// caller only routes a bare identifier here (<see
    /// cref="DataStructures.SimpleSelectPlan.IsSimpleIdentifier"/>); quoted, qualified, wildcard and aliased
    /// items keep <see cref="ApplySelectListToRows"/>.
    /// </summary>
    /// <param name="rows">The rows the point lookup returned.</param>
    /// <param name="column">The bare column identifier.</param>
    /// <returns>The projected rows.</returns>
    private static List<Dictionary<string, object>> ProjectSimpleBareColumn(
        List<Dictionary<string, object>> rows,
        string column)
    {
        if (rows.Count == 0)
        {
            return rows;
        }

        var projected = new List<Dictionary<string, object>>(rows.Count);
        foreach (var row in rows)
        {
            var value = FindValue(row, column);
            if (value is null && row.Count > 0 && !RowHasKey(row, column))
            {
                throw new InvalidOperationException($"no such column: {column}");
            }

            projected.Add(new Dictionary<string, object>(1, StringComparer.OrdinalIgnoreCase)
            {
                [column] = value ?? DBNull.Value,
            });
        }

        return projected;
    }

    /// <summary>
    /// Whether a SELECT-list item is <c>CURRENT_TIMESTAMP</c>, <c>CURRENT_DATE</c> or <c>CURRENT_TIME</c>, with or
    /// without an alias: SQL keywords that <see cref="SqlScalarExpression"/> evaluates, not columns.
    /// </summary>
    /// <param name="item">The SELECT-list item.</param>
    internal static bool IsCurrentTimeKeyword(string item)
    {
        var end = 0;
        while (end < item.Length && !char.IsWhiteSpace(item[end]))
        {
            end++;
        }

        var word = item.AsSpan(0, end);
        return word.Equals("CURRENT_TIMESTAMP", StringComparison.OrdinalIgnoreCase) ||
               word.Equals("CURRENT_DATE", StringComparison.OrdinalIgnoreCase) ||
               word.Equals("CURRENT_TIME", StringComparison.OrdinalIgnoreCase) ||
               word.Equals("LOCALTIMESTAMP", StringComparison.OrdinalIgnoreCase) ||
               word.Equals("LOCALTIME", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The value of a name that is exactly <c>CURRENT_TIMESTAMP</c>, <c>CURRENT_DATE</c> or <c>CURRENT_TIME</c>, as
    /// <see cref="SqlScalarExpression"/> evaluates it (UTC text). For the AST executor, which reads one as a column.
    /// </summary>
    /// <param name="name">The column name the parser read.</param>
    /// <param name="value">The keyword's value.</param>
    internal static bool TryEvaluateCurrentTimeKeyword(string name, out object? value)
    {
        value = null;
        if (name.Length != name.Trim().Length || !IsCurrentTimeKeyword(name) ||
            !SqlScalarExpression.TryParse(name, out var node) || !SqlScalarExpression.IsComputed(node))
        {
            return false;
        }

        value = SqlScalarExpression.Evaluate(node, row: null);
        return true;
    }

    /// <summary>
    /// Projects a SELECT list that contains computed items — <c>upper(name)</c>, <c>strftime('%Y', at) AS y</c>,
    /// <c>CAST(… AS INTEGER)</c> — evaluating each one per row with <see cref="SqlScalarExpression"/>. Plain column
    /// items are resolved exactly as <see cref="ProjectColumns"/> resolves them. A computed item is named by its alias,
    /// or by its text as written, as in SQLite.
    /// <para>
    /// Up to 2.1.4 a list with any expression in it returned the scanned row unchanged, so <c>SELECT upper(name)
    /// FROM t</c> handed an ordinal-based reader the row's first column (its <c>id</c>) instead of the function value.
    /// An item this evaluator cannot parse still leaves the rows as scanned, unless it calls a function the engine has
    /// nowhere: that is refused (<see cref="SqlFunctionNames"/>), as the scanned row is not its answer.
    /// </para>
    /// </summary>
    /// <param name="rows">The scanned rows.</param>
    /// <param name="items">The SELECT-list items, split at top-level commas.</param>
    /// <returns>The projected rows.</returns>
    private static List<Dictionary<string, object>> ProjectSelectListWithExpressions(
        List<Dictionary<string, object>> rows,
        List<string> items)
    {
        var projections = new List<(string OutputName, string SourceText, SqlScalarExpression.Node? Computed)>(items.Count);
        foreach (var item in items)
        {
            var text = item.Trim();
            var (expressionText, alias) = SplitSelectItemAlias(text);
            if (!SqlScalarExpression.TryParse(expressionText, out var node))
            {
                return SqlFunctionNames.FindUnknownCall(expressionText) is { } unknown
                    ? throw SqlFunctionNames.NoSuchFunction(unknown)
                    : rows;
            }

            projections.Add(SqlScalarExpression.IsColumn(node)
                ? (alias ?? ExtractBareColumn(expressionText), expressionText, null)
                : (alias ?? expressionText, expressionText, node));
        }

        var result = new List<Dictionary<string, object>>(rows.Count);
        foreach (var row in rows)
        {
            var projected = new Dictionary<string, object>(projections.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var (outputName, sourceText, computed) in projections)
            {
                var value = computed is null ? FindValue(row, sourceText) : SqlScalarExpression.Evaluate(computed, row);
                ProjectionKeyNameNormalizer.AddColumn(projected, outputName, value ?? DBNull.Value);
            }

            result.Add(projected);
        }

        return result;
    }

    /// <summary>
    /// Splits <c>expr AS alias</c> / <c>expr alias</c> into the expression and the unquoted alias. The alias is only
    /// taken when what precedes it parses as an expression, so <c>a || b</c> is not read as <c>a ||</c> aliased b.
    /// </summary>
    internal static (string Expression, string? Alias) SplitSelectItemAlias(string item)
    {
        // An item that reads as an expression as a whole has no alias: `b.v IS NULL` is not `b.v IS` aliased NULL.
        if (SqlScalarExpression.TryParse(item.Trim(), out _))
        {
            return (item, null);
        }

        var match = System.Text.RegularExpressions.Regex.Match(
            item,
            @"^(?<expr>.+?)\s+(?:AS\s+)?(?<alias>[A-Za-z_]\w*|\[[^\]]+\]|""[^""]+""|`[^`]+`)$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline,
            TimeSpan.FromSeconds(1));

        if (match.Success && SqlScalarExpression.TryParse(match.Groups["expr"].Value.Trim(), out _))
        {
            return (match.Groups["expr"].Value.Trim(), SqlIdentifierScanner.IdentifierText(match.Groups["alias"].Value));
        }

        return (item, null);
    }


    /// <summary>
    /// The distance functions a vector index can answer. Kept in sync with
    /// <c>SharpCoreDB.VectorSearch.VectorQueryOptimizer</c>; a name the optimizer does not know is
    /// rejected by <see cref="IVectorQueryOptimizer.CanOptimize"/> anyway.
    /// </summary>
    private static readonly string[] VectorDistanceFunctions =
    [
        "VEC_DISTANCE_COSINE",
        "VEC_DISTANCE_L2",
        "VEC_DISTANCE_DOT",
    ];

    /// <summary>
    /// Answers <c>SELECT ... ORDER BY vec_distance_*(col, vector) LIMIT k</c> from the vector index
    /// instead of scanning and sorting the table.
    /// <para>
    /// Returns <see langword="null"/> — meaning "take the scan path" — unless the index can produce
    /// exactly the rows, in exactly the shape, the query asks for. The implementation this replaces
    /// returned every column plus a <c>distance</c> key no matter what the SELECT list said, and did
    /// so for <c>DESC</c> and <c>WHERE</c> queries too, so an optimized query and an unoptimized one
    /// returned different results for the same SQL. The rows are now projected like any other SELECT,
    /// and the two shapes an ascending top-k index cannot answer fall through to the scan.
    /// </para>
    /// </summary>
    /// <param name="sql">The full statement (the ORDER BY region is parsed from here).</param>
    /// <param name="selectClause">The SELECT list, used for the distance alias and the projection.</param>
    /// <param name="tableName">The table being selected from.</param>
    /// <param name="whereStr">
    /// The WHERE clause, if any: a predicate that reduces to a key set (issue #965) is handed to the index, and every
    /// other one still refuses the route.
    /// </param>
    /// <param name="orderBy">The single token the legacy parser read after ORDER BY.</param>
    /// <param name="ascending">False when ORDER BY ... DESC was requested.</param>
    /// <param name="limit">The LIMIT value (k).</param>
    /// <param name="noEncrypt">Whether to read ciphertext.</param>
    /// <returns>Projected rows, or null when the query must be answered by a scan.</returns>
    private List<Dictionary<string, object>>? TryExecuteVectorOptimized(
        string sql,
        string selectClause,
        string tableName,
        string? whereStr,
        string? orderBy,
        bool ascending,
        int limit,
        bool noEncrypt)
    {
        if (VectorQueryOptimizer is null || string.IsNullOrEmpty(orderBy) || limit <= 0)
        {
            return null;
        }

        // An index scan returns the k nearest rows. That is not the answer to ORDER BY ... DESC, which asks
        // for the k farthest: reversing the nearest k does not give them, so that shape still scans.
        if (!ascending)
        {
            return null;
        }

        // Issue #965: a WHERE clause no longer refuses the index outright — it refuses it unless the predicate reduces
        // to a key set the index can evaluate (see TryReadVectorKeySetFilter). Post-filtering a limited top-k is what
        // this route must never do: it drops matching rows instead of fetching more of them.
        VectorKeySetFilter? filter = null;
        if (!string.IsNullOrWhiteSpace(whereStr))
        {
            filter = TryReadVectorKeySetFilter(this.tables[tableName], whereStr!);
            if (filter is null)
            {
                return null;
            }
        }

        var orderStart = sql.IndexOf(SqlConstants.ORDER, StringComparison.OrdinalIgnoreCase);
        var orderCall = orderStart >= 0 ? FindVectorDistanceCall(sql, orderStart) : null;
        var selectCall = FindVectorDistanceCall(selectClause, 0);

        // ORDER BY either re-states the distance function or names the alias the SELECT gave it.
        var distanceAlias = selectCall is { } projection ? ReadAliasAfter(selectClause, projection.End) : null;
        var orderByNamesAlias = distanceAlias is not null
            && orderBy.Trim().Equals(distanceAlias, StringComparison.OrdinalIgnoreCase);

        // When the ORDER BY re-states the call, that call is the one being ordered on; the SELECT
        // need not mention the function at all (SELECT id ... ORDER BY vec_distance_*(...)).
        (string Function, string Column, string Argument, int End) call;
        if (orderCall is { } orderedCall)
        {
            call = orderedCall;
        }
        else if (orderByNamesAlias && selectCall is { } projectedCall)
        {
            call = projectedCall;
        }
        else
        {
            return null;
        }

        if (!IsSimpleIdentifier(call.Column)
            || !VectorQueryOptimizer.CanOptimize(tableName, call.Column, call.Function, limit))
        {
            return null;
        }

        var queryVector = Unquote(call.Argument);
        if (queryVector.Length == 0)
        {
            return null;
        }

        var rows = filter is null
            ? VectorQueryOptimizer.ExecuteOptimized(
                this.tables[tableName],
                tableName,
                call.Column,
                call.Function,
                queryVector,
                limit,
                noEncrypt)
            : VectorQueryOptimizer.ExecuteOptimized(
                this.tables[tableName],
                tableName,
                call.Column,
                call.Function,
                queryVector,
                limit,
                noEncrypt,
                filter);

        // The optimizer declines when it cannot answer exactly — a hit that does not resolve to its row, an index
        // without a row-key map (issue #962), an index that cannot evaluate a filter (issue #965). Null means "take
        // the scan path", never "return fewer rows".
        return rows is null ? null : ProjectVectorRows(rows, selectClause, distanceAlias, call.Function);
    }

    /// <summary>
    /// Reads a WHERE clause that reduces to a key set a vector index can answer (issue #965): exactly
    /// <c>col = literal</c> or <c>col IN (literal, …)</c> over a hash-indexed column of a keyed table. The rows
    /// <see cref="ITable.FindByIndex"/> returns are the key set — the same lookup the scan's own indexed-WHERE path
    /// uses, so the two agree about which rows match rather than being two opinions about the same predicate.
    /// </summary>
    /// <param name="table">The table being selected from.</param>
    /// <param name="whereStr">The WHERE clause.</param>
    /// <returns>The key-set filter, or <see langword="null"/> when the predicate must be answered by the scan.</returns>
    private VectorKeySetFilter? TryReadVectorKeySetFilter(ITable table, string whereStr)
    {
        if (table is null || !TryReadKeySetPredicate(whereStr, out var column, out var literals))
        {
            return null;
        }

        var tableColumn = table.Columns.FirstOrDefault(c => c.Equals(column, StringComparison.OrdinalIgnoreCase));
        if (tableColumn is null || !table.EnsureAutoHashIndexRegistered(tableColumn))
        {
            // No hash index serves this column: the predicate would have to be resolved by scanning, which is the
            // path the query is already on. The gate is the one the table's own equality lookup uses, so "may this
            // column use a hash index" has a single answer (a declared index included).
            return null;
        }

        int columnIndex = table.Columns.IndexOf(tableColumn);
        if (columnIndex >= 0 && columnIndex < table.ColumnCollations.Count &&
            table.ColumnCollations[columnIndex] != CollationType.Binary)
        {
            // A locale-aware column compares differently in a scan than a binary hash lookup does; the scan decides.
            return null;
        }

        if (!LiteralsMatchColumnType(table.ColumnTypes[columnIndex], literals))
        {
            // The hash lookup parses a literal by the column's type while a scan compares it by SQL's coercion rules;
            // where the two can disagree — a REAL literal against an INTEGER column, a type neither reads — the scan
            // keeps the answer.
            return null;
        }

        int keyIndex = table.PrimaryKeyIndex;
        if (keyIndex < 0 || keyIndex >= table.Columns.Count)
        {
            // No primary key: the index's id → row-key map records none (issue #962), so the filter has no id space.
            return null;
        }

        var keyColumn = table.Columns[keyIndex];
        var keys = new HashSet<object>();
        foreach (var literal in literals)
        {
            foreach (var row in table.FindByIndex(tableColumn, literal))
            {
                if (row.TryGetValue(keyColumn, out var key) && key is not null and not DBNull)
                {
                    keys.Add(key);
                }
            }
        }

        return new VectorKeySetFilter(tableColumn, keys);
    }

    /// <summary>
    /// Reads the column and the matched values of the two predicate shapes issue #965 admits: <c>col = literal</c> and
    /// <c>col IN (literal, …)</c>. A combination (AND/OR), a negation, a range, a NULL in the list, a function or a
    /// qualified column all return <see langword="false"/> — those predicates are not an id set.
    /// </summary>
    /// <param name="whereStr">The WHERE clause.</param>
    /// <param name="column">The bare column name the predicate is written over.</param>
    /// <param name="literals">The literal texts the column must equal, unquoted.</param>
    /// <returns>True when the predicate reduces to those values.</returns>
    private static bool TryReadKeySetPredicate(string whereStr, out string column, out List<string> literals)
    {
        column = string.Empty;
        literals = [];

        var condition = SqlInPredicate.StripOuterParentheses(whereStr.Trim());
        if (condition.Length == 0 || condition.StartsWith("NOT", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // One predicate only: a top-level AND/OR is a combination, and reading its first half as the whole id set
        // would return rows the rest of the clause excluded.
        if (SqlInPredicate.SplitTopLevelLogical(condition, "OR").Count > 1 ||
            SqlInPredicate.SplitTopLevelLogical(condition, "AND").Count > 1)
        {
            return false;
        }

        if (SqlInPredicate.TryParsePredicate(condition, out var inPredicate))
        {
            // A negated list, a tuple list and a list holding NULL are not an id set (the last is not two-valued).
            if (!inPredicate.IsScalar || inPredicate.Negated || inPredicate.HasNull)
            {
                return false;
            }

            column = inPredicate.Columns[0];
            literals = [.. inPredicate.Rows.Select(row => row[0])];
            return literals.Count > 0;
        }

        return TryReadEqualityPredicate(condition, out column, out literals);
    }

    /// <summary>
    /// Reads <c>col = literal</c>: a bare column on the left of the equality and a single quoted or numeric literal on
    /// the right, and nothing else (issue #965).
    /// </summary>
    /// <param name="condition">One WHERE predicate, outer parentheses stripped.</param>
    /// <param name="column">The column name.</param>
    /// <param name="literals">The literal text, unquoted, as the single element.</param>
    /// <returns>True when the condition is that equality.</returns>
    private static bool TryReadEqualityPredicate(string condition, out string column, out List<string> literals)
    {
        column = string.Empty;
        literals = [];

        int eq = condition.IndexOf('=', StringComparison.Ordinal);
        if (eq <= 0 || eq >= condition.Length - 1)
        {
            return false;
        }

        // <=, >=, !=, <> and == are not the equality this admission is written for.
        if (condition[eq - 1] is '<' or '>' or '!' or '=' || condition[eq + 1] == '=')
        {
            return false;
        }

        var left = condition[..eq].Trim();
        var right = condition[(eq + 1)..].Trim();
        if (!IsSimpleIdentifier(left) || !TryReadLiteralText(right, out var literal))
        {
            return false;
        }

        column = left;
        literals = [literal];
        return true;
    }

    /// <summary>
    /// Reads the text of a value literal the way a hash-index lookup takes it: one single-quoted string (unquoted) or
    /// one number. A column reference, a function call, an expression or <c>NULL</c> is refused (issue #965).
    /// </summary>
    /// <param name="text">The right-hand side of the predicate.</param>
    /// <param name="literal">The literal text.</param>
    /// <returns>True when the text is a single literal.</returns>
    private static bool TryReadLiteralText(string text, out string literal)
    {
        literal = string.Empty;
        if (text.Length == 0)
        {
            return false;
        }

        if (text[0] == '\'')
        {
            // Exactly one quoted literal: its closing quote has to be the last character of the predicate.
            if (SqlLiteralScanner.FindClosingQuote(text, 0, out _) != text.Length - 1)
            {
                return false;
            }

            literal = SqlLiteralScanner.Unquote(text);
            return true;
        }

        foreach (char c in text)
        {
            if (!char.IsAsciiDigit(c) && c is not ('.' or '-' or '+' or 'e' or 'E'))
            {
                return false;
            }
        }

        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
        {
            return false;
        }

        literal = text;
        return true;
    }

    /// <summary>
    /// True when every literal is one the hash lookup reads exactly as the column stores it (issue #965): an integer
    /// literal for an INTEGER column, a number for a LONG/REAL column, any literal for a TEXT column. A type the hash
    /// lookup does not parse by its declared type — a date, a GUID, a blob — is declined, so the scan answers.
    /// </summary>
    /// <param name="columnType">The declared type of the filtered column.</param>
    /// <param name="literals">The literal texts the column must equal.</param>
    /// <returns>True when every literal is canonical for the column's type.</returns>
    private static bool LiteralsMatchColumnType(DataType columnType, List<string> literals)
    {
        foreach (var literal in literals)
        {
            bool fits = columnType switch
            {
                DataType.Integer => int.TryParse(literal, NumberStyles.Integer, CultureInfo.InvariantCulture, out _),
                DataType.Long => long.TryParse(literal, NumberStyles.Integer, CultureInfo.InvariantCulture, out _),
                DataType.Real => double.TryParse(literal, NumberStyles.Float, CultureInfo.InvariantCulture, out _),
                DataType.String => true,
                _ => false,
            };

            if (!fits)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Finds the first <c>vec_distance_*(column, vector)</c> call at or after <paramref name="start"/>
    /// and returns its function name, its column (bare name), its second argument as written, and the
    /// index of its closing parenthesis.
    /// </summary>
    /// <param name="text">The text to search.</param>
    /// <param name="start">The index to start searching from.</param>
    /// <returns>The parsed call, or null when there is none.</returns>
    private static (string Function, string Column, string Argument, int End)? FindVectorDistanceCall(string text, int start)
    {
        var searchFrom = Math.Min(start, text.Length);
        var bestIndex = -1;
        string? function = null;

        foreach (var candidate in VectorDistanceFunctions)
        {
            var index = text.IndexOf(candidate, searchFrom, StringComparison.OrdinalIgnoreCase);
            if (index >= 0 && (bestIndex < 0 || index < bestIndex))
            {
                bestIndex = index;
                function = candidate;
            }
        }

        if (function is null)
        {
            return null;
        }

        var open = text.IndexOf('(', bestIndex);
        if (open < 0)
        {
            return null;
        }

        var close = FindClosingParenthesis(text, open);
        if (close < 0)
        {
            return null;
        }

        var arguments = SplitVectorArguments(text[(open + 1)..close]);
        if (arguments.Count < 2)
        {
            return null;
        }

        return (function, ExtractBareColumn(arguments[0]), arguments[1], close);
    }

    /// <summary>
    /// Returns the index of the parenthesis matching the one at <paramref name="open"/>, tracking
    /// nesting and skipping quoted text.
    /// </summary>
    /// <param name="text">The text holding the parentheses.</param>
    /// <param name="open">The index of the opening parenthesis.</param>
    /// <returns>The index of the closing parenthesis, or -1 when unbalanced.</returns>
    private static int FindClosingParenthesis(string text, int open)
    {
        var depth = 0;
        var inQuote = false;

        for (var i = open; i < text.Length; i++)
        {
            var c = text[i];

            if (c == '\'')
            {
                inQuote = !inQuote;
                continue;
            }

            if (inQuote)
            {
                continue;
            }

            if (c == '(')
            {
                depth++;
            }
            else if (c == ')' && --depth == 0)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Splits the argument list of a function call on its top-level commas, so a vector literal or a
    /// nested call inside one argument stays in one piece. Brackets and braces count as nesting too:
    /// a bound <c>float[]</c> parameter arrives as an unquoted <c>[1,0,0,0]</c>, whose commas are
    /// part of the value, and splitting there would leave <c>[1</c> as the query vector.
    /// </summary>
    /// <param name="arguments">The text between the parentheses.</param>
    /// <returns>The trimmed arguments.</returns>
    private static List<string> SplitVectorArguments(string arguments)
    {
        var items = new List<string>();
        var current = new System.Text.StringBuilder();
        var nesting = 0;
        var inQuote = false;

        foreach (var c in arguments)
        {
            if (c == '\'')
            {
                inQuote = !inQuote;
            }

            if (!inQuote)
            {
                if (c is '(' or '[' or '{')
                {
                    nesting++;
                }
                else if (c is ')' or ']' or '}')
                {
                    if (nesting > 0)
                    {
                        nesting--;
                    }
                }
                else if (c == ',' && nesting == 0)
                {
                    items.Add(current.ToString().Trim());
                    current.Clear();
                    continue;
                }
            }

            current.Append(c);
        }

        if (current.Length > 0)
        {
            items.Add(current.ToString().Trim());
        }

        return items;
    }

    /// <summary>
    /// Reads an alias that follows a parsed call: <c>... ) AS distance</c> or the bare form
    /// <c>... ) distance</c>. Returns null when the next token is punctuation, an operator, or the
    /// end of the clause.
    /// </summary>
    /// <param name="text">The clause the call was parsed from.</param>
    /// <param name="callEnd">The index of the call's closing parenthesis.</param>
    /// <returns>The alias, or null.</returns>
    private static string? ReadAliasAfter(string text, int callEnd)
    {
        if (callEnd + 1 >= text.Length)
        {
            return null;
        }

        var rest = text[(callEnd + 1)..].TrimStart();

        if (rest.StartsWith("AS", StringComparison.OrdinalIgnoreCase)
            && rest.Length > 2
            && char.IsWhiteSpace(rest[2]))
        {
            rest = rest[2..].TrimStart();
        }

        var end = 0;
        while (end < rest.Length && (char.IsLetterOrDigit(rest[end]) || rest[end] == '_'))
        {
            end++;
        }

        return end == 0 ? null : rest[..end];
    }

    /// <summary>
    /// Projects rows returned by the vector index onto the SELECT list, substituting the
    /// <c>distance</c> the optimizer injected for the distance expression itself. The scan path
    /// around it does not project, so this is what keeps an optimized query's column set identical
    /// to the same query without an index.
    /// </summary>
    /// <param name="rows">Rows from the optimizer's <c>ExecuteOptimized</c>, filtered or not (issue #965).</param>
    /// <param name="selectClause">The SELECT list.</param>
    /// <param name="distanceAlias">The alias given to the distance expression, if any.</param>
    /// <param name="distanceFunction">The distance function name used by the query.</param>
    /// <returns>The projected rows.</returns>
    private static List<Dictionary<string, object>> ProjectVectorRows(
        List<Dictionary<string, object>> rows,
        string selectClause,
        string? distanceAlias,
        string distanceFunction)
    {
        var items = SplitVectorArguments(selectClause);
        var distanceKey = string.IsNullOrEmpty(distanceAlias) ? "distance" : distanceAlias;
        var selectAll = items.Count == 1 && items[0].Trim() == "*";

        var result = new List<Dictionary<string, object>>(rows.Count);
        foreach (var row in rows)
        {
            if (selectAll)
            {
                // `SELECT *` asked for the row, not for the ordering expression.
                result.Add(new Dictionary<string, object>(row, StringComparer.OrdinalIgnoreCase));
                continue;
            }

            var projected = new Dictionary<string, object>(items.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                var (expression, alias) = SplitSelectItem(item);

                if (expression.Contains(distanceFunction, StringComparison.OrdinalIgnoreCase))
                {
                    ProjectionKeyNameNormalizer.AddColumn(
                        projected,
                        alias ?? distanceKey,
                        row.TryGetValue("distance", out var distance) ? distance : DBNull.Value);
                    continue;
                }

                ProjectionKeyNameNormalizer.AddColumn(projected, alias ?? ExtractBareColumn(expression), FindValue(row, expression) ?? DBNull.Value);
            }

            result.Add(projected);
        }

        return result;
    }

    /// <summary>
    /// Splits one SELECT item into its expression and its alias, using the same rule the join
    /// projection uses (<c>expr AS alias</c> or <c>expr alias</c>).
    /// </summary>
    /// <param name="item">One comma-separated SELECT item.</param>
    /// <returns>The expression and the alias, if any.</returns>
    private static (string Expression, string? Alias) SplitSelectItem(string item)
    {
        var trimmed = item.Trim();
        var match = System.Text.RegularExpressions.Regex.Match(
            trimmed,
            @"^(.+?)\s+(?:AS\s+)?(\w+)$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase,
            TimeSpan.FromSeconds(1));

        return match.Success
            ? (match.Groups[1].Value.Trim(), match.Groups[2].Value.Trim())
            : (trimmed, null);
    }

    /// <summary>
    /// Returns true when the value is a plain column reference (letters, digits, underscore), so a
    /// numeric literal or an expression can never be handed to the index registry as a column name.
    /// </summary>
    /// <param name="value">The candidate column name.</param>
    /// <returns>True when the value is a simple identifier.</returns>
    private static bool IsSimpleIdentifier(string value)
    {
        if (value.Length == 0 || !(char.IsLetter(value[0]) || value[0] == '_'))
        {
            return false;
        }

        foreach (var c in value)
        {
            if (!(char.IsLetterOrDigit(c) || c == '_'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Strips the surrounding quotes from a SQL string literal, leaving a vector literal such as
    /// <c>[0.25,0.5,0.75,1]</c> as the text the optimizer's vector reader expects.
    /// </summary>
    /// <param name="value">The literal as written in the statement.</param>
    /// <returns>The unquoted value.</returns>
    private static string Unquote(string value) => value.Trim().Trim('\'', '"');

    /// <summary>
    /// Executes COUNT(*) aggregate query with modern patterns.
    /// ✅ MODERNIZED: Uses pattern matching and null-coalescing.
    /// ✅ FIXED: Now passes WHERE clause to table.Select() for correct IN operator handling.
    /// </summary>
    private List<Dictionary<string, object>> ExecuteCountStar(string selectClause, string[] parts)
    {
        var sql = string.Join(" ", parts);
        var tableName = ExtractMainTableNameFromSql(sql, 0) ?? SelectFallbackTableName(parts.Skip(1).ToArray());

        if (!this.tables.ContainsKey(tableName))
            throw new InvalidOperationException(SqlErrors.NoSuchTable(tableName));

        string? whereStr = ExtractWhereClause(parts, IndexOfKeyword(parts, SqlConstants.WHERE));
        SqlPredicateSyntax.ThrowIfIncomplete(whereStr);   // issue #977: a predicate cut off mid-way is "incomplete input"

        // ✅ FIX: Pass WHERE clause to table.Select() so EvaluateCondition() can handle IN operator correctly
        var allRows = this.tables[tableName].Select(whereStr, orderBy: null, asc: true, noEncrypt: false);

        // SQLite names the projection: the alias when the statement gives one (`COUNT(*) AS c` → `c`), otherwise the
        // expression text as written (`COUNT(*)`) (#1177).
        var outputName = ExtractCountAlias(selectClause) ?? selectClause.Trim();

        // Issue #1165: LIMIT/OFFSET apply to the one aggregate row too — LIMIT 0 returns no rows and an OFFSET past
        // that row skips it. This shortcut used to ignore both clauses and always answer one row.
        var limitIdx = IndexOfKeyword(parts, SqlConstants.LIMIT);
        if (limitIdx > 0)
        {
            var (limit, offset) = ParseLimitClause(parts, limitIdx);
            if (offset is > 0 || limit is 0)
                return [];
        }

        return [new Dictionary<string, object> { { outputName, (long)allRows.Count } }];
    }

    /// <summary>
    /// Matches a <c>COUNT(*)</c> item anywhere in a select list.
    /// </summary>
    private static readonly Regex CountStarRegex = new(
        @"COUNT\s*\(\s*\*\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// Output name of a <c>COUNT(*)</c> item: its alias when the statement names one, otherwise the expression text.
    /// </summary>
    /// <param name="selectClause">The text between <c>SELECT</c> and <c>FROM</c>.</param>
    /// <returns>The column name.</returns>
    private static string CountStarColumnName(string selectClause) => ExtractCountAlias(selectClause) ?? selectClause.Trim();

    /// <summary>
    /// Whether the SELECT list is exactly one <c>COUNT(*)</c> item (an alias allowed) — the only shape the fast
    /// count path may answer.
    /// </summary>
    /// <param name="selectClause">The text between <c>SELECT</c> and <c>FROM</c>.</param>
    /// <returns><see langword="true"/> when the clause is a single <c>COUNT(*)</c>.</returns>
    private static bool IsSingleCountStarProjection(string selectClause) =>
        CountStarProjectionRegex.IsMatch(selectClause.Trim());

    /// <summary>
    /// <c>COUNT(*) [AS alias]</c> with optional whitespace; anything else (a second item, an expression, GROUP BY)
    /// belongs to the aggregate path.
    /// </summary>
    private static readonly Regex CountStarProjectionRegex = new(
        @"^COUNT\s*\(\s*\*\s*\)(?:\s+(?:AS\s+)?[A-Za-z_]\w*)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// ✅ NEW: Parses LIMIT and OFFSET clauses, returning tuple for modern pattern matching.
    /// </summary>
    /// <summary>
    /// Evaluates a SQLite LIMIT/OFFSET expression. SQLite accepts any scalar integer expression there
    /// (<c>LIMIT 1 + 1 OFFSET 1</c>, <c>LIMIT -1 OFFSET 2</c>), not just a bare integer literal.
    /// </summary>
    internal static bool TryEvaluatePagingExpression(string text, out long value)
    {
        value = 0;
        string trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }

        if (long.TryParse(trimmed, System.Globalization.NumberStyles.AllowLeadingSign,
                System.Globalization.CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        if (!SqlScalarExpression.TryParse(trimmed, out var node))
        {
            return false;
        }

        try
        {
            object? evaluated = SqlScalarExpression.Evaluate(node, new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase));
            switch (evaluated)
            {
                case null or DBNull:
                    return false;
                case sbyte or byte or short or ushort or int or uint or long or ulong:
                    value = Convert.ToInt64(evaluated, System.Globalization.CultureInfo.InvariantCulture);
                    return true;
                case float or double or decimal:
                    double real = Convert.ToDouble(evaluated, System.Globalization.CultureInfo.InvariantCulture);
                    if (double.IsNaN(real) || double.IsInfinity(real))
                    {
                        return false;
                    }

                    value = (long)Math.Truncate(real);
                    return true;
                default:
                    return false;
            }
        }
        catch
        {
            return false;
        }
    }

    private static (int? limit, int? offset) ParseLimitClause(string[] parts, int limitIdx)
    {
        if (limitIdx <= 0)
            return (null, null);

        // SQLite's forms: LIMIT n, LIMIT n OFFSET m and LIMIT m, n, where n and m are integer expressions; a negative
        // count means no limit (linq2db writes LIMIT -1 OFFSET m for Skip without Take). Up to 2.1.4 the two
        // OFFSET-bearing forms threw "Invalid LIMIT clause" — so every linq2db Skip()/Take() failed on this path.
        var limitText = string.Join(" ", parts.Skip(limitIdx + 1)).Trim().TrimEnd(';').Trim();
        int offsetKeyword = FirstTopLevelKeyword(limitText, 0, "OFFSET");
        if (offsetKeyword >= 0)
        {
            string countText = limitText[..offsetKeyword].Trim();
            string offsetText = limitText[(offsetKeyword + "OFFSET".Length)..].Trim();
            if (TryEvaluatePagingExpression(countText, out var count) &&
                TryEvaluatePagingExpression(offsetText, out var offsetNumber))
            {
                int offsetValue = (int)Math.Clamp(offsetNumber, 0, int.MaxValue);
                return (count < 0 ? null : (int)Math.Min(count, int.MaxValue), offsetValue);
            }
        }
        else
        {
            List<string> commaParts = SqlInPredicate.SplitTopLevelComma(limitText);
            if (commaParts.Count == 2 &&
                TryEvaluatePagingExpression(commaParts[0], out var commaOffset) &&
                TryEvaluatePagingExpression(commaParts[1], out var commaCount))
            {
                int offsetValue = (int)Math.Clamp(commaOffset, 0, int.MaxValue);
                return (commaCount < 0 ? null : (int)Math.Min(commaCount, int.MaxValue), offsetValue);
            }

            if (TryEvaluatePagingExpression(limitText, out var singleCount))
            {
                return (singleCount < 0 ? null : (int)Math.Min(singleCount, int.MaxValue), null);
            }
        }

        var limitParts = parts.Skip(limitIdx + 1).ToArray();
        if (limitParts.Length == 1)
        {
            if (int.TryParse(limitParts[0], out var limit))
                return (limit, null);

            // Handle OFFSET X shorthand
            if (limitParts[0].StartsWith(SqlConstants.OFFSET, StringComparison.OrdinalIgnoreCase))
            {
                var offsetValue = limitParts[0][6..].Trim();
                if (int.TryParse(offsetValue, out var offset))
                    return (null, offset);
            }
        }
        else if (limitParts.Length == 2)
        {
            if (int.TryParse(limitParts[0], out var offset) && offset >= 0)
            {
                if (int.TryParse(limitParts[1], out var limit) && limit > 0)
                    return (limit, offset);
            }
        }

        throw new ArgumentException("Invalid LIMIT clause");
    }

    /// <summary>
    /// Whether the tokenized statement carries a LIMIT keyword. Case-insensitive on purpose: the clause lookups
    /// this guard runs beside used to be ordinal (<see cref="Array.IndexOf{T}(T[], T)"/>), so a lower-case
    /// <c>limit</c> must not be mistaken for an absent one.
    /// </summary>
    private static bool HasLimitKeyword(string[] parts) => IndexOfKeyword(parts, SqlConstants.LIMIT) >= 0;

    /// <summary>
    /// Finds a SQL keyword in the tokenized statement, case-insensitively. SQL keywords are case-insensitive, but
    /// <see cref="Array.IndexOf{T}(T[], T)"/> compares ordinally: every lower-case statement
    /// (<c>select id from t limit 1</c>) missed its clauses and was answered as a literal SELECT — one row
    /// containing the SELECT text (found while reproducing issue #546).
    /// </summary>
    /// <param name="parts">The tokenized statement.</param>
    /// <param name="keyword">The keyword to find.</param>
    /// <param name="start">The index to start at.</param>
    /// <returns>The index of the keyword, or <c>-1</c>.</returns>
    private static int IndexOfKeyword(string[] parts, string keyword, int start = 0)
    {
        for (int i = start; i < parts.Length; i++)
        {
            if (parts[i].Equals(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Rewrites the first <c>FROM &lt;view&gt;</c> into SQLite's <c>FROM (&lt;view select&gt;) AS &lt;view&gt;</c> so the
    /// enhanced parser's derived-table path (<see cref="HandleDerivedTable"/>) expands a view (issue #580 gap 1).
    /// </summary>
    /// <param name="sql">The original statement.</param>
    /// <param name="viewName">The view name that appeared after <c>FROM</c>.</param>
    /// <param name="viewSelect">The view's defining SELECT.</param>
    /// <returns>The rewritten statement, or the original when no <c>FROM &lt;view&gt;</c> is found.</returns>
    private static string RewriteViewFromAsDerived(
        string sql, string viewName, string viewSelect, IReadOnlyList<string>? columns = null)
    {
        var regex = new System.Text.RegularExpressions.Regex(
            @"\bFROM\s+" + System.Text.RegularExpressions.Regex.Escape(viewName) + @"\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase,
            TimeSpan.FromSeconds(1));

        if (!regex.IsMatch(sql))
        {
            return sql;
        }

        var aliasColumns = columns is { Count: > 0 } ? $"({string.Join(", ", columns)})" : string.Empty;
        return regex.Replace(sql, _ => $"FROM ({viewSelect}) AS {viewName}{aliasColumns}", 1);
    }

    private List<Dictionary<string, object>> HandleDerivedTable(string sql, bool noEncrypt, Dictionary<string, object?>? parameters = null)
    {
        // Route all queries (including JOINs) through the enhanced parser + AstExecutor
        try
        {
            // Bind parameters before parsing so the AST contains literal values
            if (parameters != null && parameters.Count > 0)
            {
                sql = SqlParser.BindParameters(sql, parameters);
            }

            var ast = ParseStrictWithEnhancedParser(sql);

            if (ast is SelectNode selectNode)
            {
                var executor = new AstExecutor(this.tables, noEncrypt, parameters) { ReadsHiddenColumns = _readsHiddenColumns };
                return executor.ExecuteSelect(selectNode);
            }

            if (ast is SetOperationNode setOpNode)
            {
                var executor = new AstExecutor(this.tables, noEncrypt, parameters) { ReadsHiddenColumns = _readsHiddenColumns };
                return executor.ExecuteSetOperation(setOpNode);
            }

            throw new InvalidOperationException($"Parsed AST is not a SELECT node. Got: {ast.GetType().Name}");
        }
        catch (NotImplementedException)
        {
            throw;
        }
        catch (SqlSyntaxException)
        {
            // A statement this engine cannot read is reported as such; wrapping it in "Failed to process derived table"
            // hid the position and the offending text from the caller.
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to process derived table: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Executes JOIN queries by parsing SQL and delegating to JoinExecutor.
    /// Supports INNER, LEFT, RIGHT, FULL OUTER, and CROSS JOIN.
    /// </summary>
    private List<Dictionary<string, object>> ExecuteJoinQueryDirect(string sql)
    {
        // The patterns below read bare identifiers. linq2db's SQLite dialect quotes every table, alias and column
        // ([orders] [o] ... ON [p].[order_id] = [o].[id]), so FROM did not match and the join was refused.
        sql = UnquoteSimpleIdentifiers(sql);

        // AUTO-ROWID: the legacy join path reads rows with Select(), which strips the hidden rowid storage columns.
        // When the statement asks for one, read both sides with the hidden columns kept so the JOIN and SELECT list
        // can resolve `t.rowid`/`u.rowid` exactly as a single-table query does.
        bool includeHidden = sql.Contains(Constants.PersistenceConstants.VirtualRowIdColumnName, StringComparison.OrdinalIgnoreCase) ||
            sql.Contains(Constants.PersistenceConstants.InternalRowIdColumnName, StringComparison.OrdinalIgnoreCase);

        List<Dictionary<string, object>> ReadRows(ITable table)
        {
            if (includeHidden && table is Table or SingleFileTable)
            {
                return table.SelectIncludingRowId(where: null, orderBy: null, asc: true, false);
            }

            return table.Select(where: null, orderBy: null, asc: true, false);
        }

        var fromPos = IndexOfTopLevelKeyword(sql, SqlConstants.FROM, 0);
        if (fromPos < 0)
            throw new InvalidOperationException("Cannot parse FROM clause in JOIN query");

        // The clauses after the joins, found at the top level only: outside string literals and parentheses. A plain word
        // search found them inside a literal, so WHERE b.v = 'ORDER' ended the WHERE at the quote and matched no row,
        // WHERE b.v = 'LIMIT 1' failed with "Invalid LIMIT clause", and ON ... = 'LIMIT 1' cut the ON clause short. A
        // subquery's own ORDER BY or LIMIT is inside parentheses, so it no longer ends the outer clause either.
        var wherePos = IndexOfTopLevelKeyword(sql, WhereKeyword, 0);
        var orderPos = IndexOfTopLevelKeyword(sql, OrderKeyword, 0);
        var limitPos = IndexOfTopLevelKeyword(sql, SqlConstants.LIMIT, 0);

        // 1. Parse the FROM clause: its first table and every join — `JOIN … ON`, `JOIN … USING (…)`,
        // `NATURAL [LEFT/RIGHT/FULL] JOIN`, comma joins `FROM a, b` and bare/CROSS joins without a condition — up to
        // the first clause that follows them. A regex read the joins before, so NATURAL was taken for the first
        // table's alias (a cross join), USING did not match at all, and a comma join was never seen.
        var joinsEnd = FirstTopLevelKeyword(sql, 0, WhereKeyword, GroupKeyword, HavingKeyword, OrderKeyword, SqlConstants.LIMIT);
        var (firstSource, joinSources) = ParseLegacyFromSources(
            sql, fromPos + SqlConstants.FROM.Length, joinsEnd >= 0 ? joinsEnd : sql.Length);

        if (!this.tables.TryGetValue(firstSource.TableName, out var firstTable))
            throw new InvalidOperationException(SqlErrors.NoSuchTable(firstSource.TableName));

        var currentRows = ReadRows(firstTable);
        var currentAlias = firstSource.Alias;

        // The right side's copies of NATURAL/USING join columns: SQLite's `SELECT *` answers each shared column once.
        var hiddenStarColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // The sources merged into `currentRows` so far. A chained RIGHT/FULL join needs their columns as NULL
        // placeholders when the merged left side has no rows at all; `MergeRows` receives a null left alias there, so the
        // keys have to be handed over already qualified.
        var joinedSources = new List<(string Alias, ITable Table)> { (currentAlias, firstTable) };

        List<string> LeftKeysForNulls()
        {
            var keys = new List<string>();

            if (currentAlias is not null)
            {
                // First join: MergeRows prefixes these with the alias itself.
                keys.AddRange(firstTable.Columns);
                return keys;
            }

            foreach (var (sourceAlias, sourceTable) in joinedSources)
            {
                foreach (var column in sourceTable.Columns)
                {
                    keys.Add($"{sourceAlias}.{column}");
                }
            }

            return keys;
        }

        // 2. Execute each join in FROM order.
        foreach (var source in joinSources)
        {
            if (!this.tables.TryGetValue(source.TableName, out var joinTable))
                throw new InvalidOperationException(SqlErrors.NoSuchTable(source.TableName));

            var joinAlias = source.Alias;
            var rightRows = ReadRows(joinTable);

            // Build the condition: an ON clause, a NATURAL/USING column equality (SQLite's rule), or none — a join
            // without a condition pairs every row of each side, as SQLite does.
            Func<Dictionary<string, object>, Dictionary<string, object>, bool> condition;
            bool conditioned;
            if (source.IsNatural || source.UsingColumns.Count > 0)
            {
                var leftSources = joinedSources.ConvertAll(static s => (s.Alias, (IReadOnlyList<string>)s.Table.Columns));
                var pairs = JoinColumns.Resolve(source.IsNatural, source.UsingColumns, leftSources, joinTable.Columns);
                foreach (var pair in pairs)
                {
                    hiddenStarColumns.Add($"{joinAlias}.{pair.RightColumn}");
                }

                condition = BuildColumnEqualityJoinCondition(pairs, leftRowsAreBare: currentAlias is not null);
                conditioned = true;
            }
            else if (source.OnClause.Length > 0)
            {
                condition = BuildOnCondition(source.OnClause, currentAlias, joinAlias);
                conditioned = true;
            }
            else
            {
                condition = static (_, _) => true;
                conditioned = false;
            }

            IEnumerable<Dictionary<string, object>> joined = source.Kind switch
            {
                LegacyJoinKind.Left
                    => JoinExecutor.ExecuteLeftJoin(currentRows, rightRows, currentAlias, joinAlias, condition, joinTable.Columns),
                LegacyJoinKind.Right
                    => JoinExecutor.ExecuteRightJoin(currentRows, rightRows, currentAlias, joinAlias, condition, LeftKeysForNulls()),
                LegacyJoinKind.Full
                    => JoinExecutor.ExecuteFullJoin(currentRows, rightRows, currentAlias, joinAlias, condition, LeftKeysForNulls(), joinTable.Columns),
                LegacyJoinKind.Cross when !conditioned
                    => JoinExecutor.ExecuteCrossJoin(currentRows, rightRows, currentAlias, joinAlias),
                _ => JoinExecutor.ExecuteInnerJoin(currentRows, rightRows, currentAlias, joinAlias, condition),
            };

            currentRows = joined.ToList();
            joinedSources.Add((joinAlias, joinTable));
            // Result rows already have alias-prefixed column names; prevent double-prefixing in next join
            currentAlias = null;
        }

        // 3. Apply WHERE filter (on aliased column names). It ends at GROUP BY or HAVING as well as at ORDER BY or LIMIT:
        // WHERE a.id > 1 GROUP BY a.id reached the evaluator with its GROUP BY attached.
        if (wherePos >= 0)
        {
            var end = FirstTopLevelKeyword(sql, wherePos + 5, GroupKeyword, HavingKeyword, OrderKeyword, SqlConstants.LIMIT);
            if (end < 0)
                end = sql.Length;
            var whereClause = sql.Substring(wherePos + 5, end - wherePos - 5).Trim();
            currentRows = [.. currentRows.Where(r => EvaluateJoinRowWhere(r, whereClause))];
        }

        // 4. Apply ORDER BY — the whole list as the single-table path reads it (SqlOrderBy): every key with its own
        // direction, expressions (LENGTH(p.name), c.score * -1), aliases and ordinals. Up to 2.1.4 only the first token of
        // the first key was read, so a second key, an expression or a DESC after an expression was ignored.
        var byPos = orderPos >= 0 ? IndexOfTopLevelKeyword(sql, "BY", orderPos + 5) : -1;
        if (byPos >= 0)
        {
            int end = limitPos > byPos ? limitPos : sql.Length;
            var orderClause = sql.Substring(byPos + 2, end - byPos - 2).Trim();
            var joinSelect = System.Text.RegularExpressions.Regex.Match(
                sql, @"SELECT\s+(.*?)\s+FROM\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline, TimeSpan.FromSeconds(1));
            var orderSelect = joinSelect.Success ? joinSelect.Groups[1].Value.Trim() : "*";
            if (StartsWithDistinct(orderSelect))
            {
                orderSelect = orderSelect[8..].TrimStart();
            }

            var orderTerms = SqlOrderBy.TryParse(orderClause, orderSelect);
            currentRows = orderTerms is null
                ? ApplyJoinOrderBy(currentRows, orderClause)
                : SqlOrderBy.Sort(currentRows, orderTerms, table: null);
        }

        // 4b. Apply SELECT column projection and aliases, before LIMIT, so that a DISTINCT counts toward the limit as SQLite
        // counts it.
        var selectMatch = System.Text.RegularExpressions.Regex.Match(
            sql, @"SELECT\s+(.*?)\s+FROM\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline, TimeSpan.FromSeconds(1));

        if (selectMatch.Success)
        {
            var selectClause = selectMatch.Groups[1].Value.Trim();

            // SELECT DISTINCT kept the word as part of its first item, which then matched no column (a NULL per row),
            // and no duplicate was removed.
            var distinct = StartsWithDistinct(selectClause);
            if (distinct)
            {
                selectClause = selectClause[8..].TrimStart();
            }

            if (includeHidden && selectClause == "*")
            {
                RemoveHiddenKeys(currentRows);
            }

            if (selectClause != "*")
            {
                // A CURRENT_* keyword is not a column, so a list holding one is projected by the evaluator (as the
                // single-table path does); any other list keeps the column projection the join path always used.
                var items = SqlInPredicate.SplitTopLevelComma(selectClause);
                currentRows = items.Any(static item => IsCurrentTimeKeyword(item.Trim()))
                    ? ProjectSelectListWithExpressions(currentRows, items)
                    : ProjectColumns(currentRows, selectClause);
            }
            else if (hiddenStarColumns.Count > 0)
            {
                // NATURAL/USING: the shared column is answered once, from the left side (SQLite's `SELECT *`).
                currentRows = [.. currentRows.Select(row =>
                {
                    var visible = new Dictionary<string, object>(row.Count, StringComparer.OrdinalIgnoreCase);
                    foreach (var (key, value) in row)
                    {
                        if (!hiddenStarColumns.Contains(key))
                        {
                            visible[key] = value;
                        }
                    }

                    return visible;
                })];
            }

            if (distinct)
            {
                currentRows = RemoveDuplicateRows(currentRows);
            }
        }

        // 5. Apply LIMIT / OFFSET, in SQLite's three forms (LIMIT n, LIMIT n OFFSET m, LIMIT m, n). Up to 2.1.4 the OFFSET
        // was ignored and LIMIT 0 returned every row.
        if (limitPos >= 0)
        {
            string[] limitParts = [SelectKeyword, .. sql[limitPos..].Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)];
            var (joinLimit, joinOffset) = ParseLimitClause(limitParts, 1);
            if (joinOffset is > 0)
                currentRows = [.. currentRows.Skip(joinOffset.Value)];
            if (joinLimit.HasValue)
                currentRows = [.. currentRows.Take(joinLimit.Value)];
        }

        return currentRows;
    }

    /// <summary>The kind of a join in the legacy join path (see <see cref="ParseLegacyFromSources"/>).</summary>
    private enum LegacyJoinKind
    {
        Inner,
        Left,
        Right,
        Full,
        Cross,
    }

    /// <summary>
    /// One source of the legacy join path's FROM clause: its table and alias, and the join that brings it in.
    /// </summary>
    private sealed record LegacyJoinSource(
        string TableName, string Alias, LegacyJoinKind Kind, bool IsNatural, string OnClause, List<string> UsingColumns);

    /// <summary>
    /// Parses the FROM clause of a join statement for <see cref="ExecuteJoinQueryDirect"/>: the first table, then each
    /// join in order — <c>JOIN</c>, <c>[INNER|LEFT|RIGHT|FULL|CROSS] [OUTER] JOIN</c>,
    /// <c>NATURAL [LEFT|RIGHT|FULL|CROSS] [OUTER] JOIN</c>, with an optional <c>ON</c> condition or <c>USING (cols)</c>
    /// list — and the comma join <c>FROM a, b</c>, which is a join without a condition. The text is scanned rather than
    /// matched by a regex, so a keyword inside an ON literal or a subquery no longer ends the clause, and NATURAL, USING
    /// and the comma are all read.
    /// </summary>
    /// <param name="sql">The statement, after <see cref="UnquoteSimpleIdentifiers"/>.</param>
    /// <param name="start">The index just after FROM.</param>
    /// <param name="end">The index where the clause after the joins starts, or the statement's length.</param>
    /// <returns>The first source and the joins in FROM order.</returns>
    private static (LegacyJoinSource First, List<LegacyJoinSource> Joins) ParseLegacyFromSources(string sql, int start, int end)
    {
        int position = start;
        var (firstTable, firstAlias) = ReadLegacyTable(sql, ref position, end);
        var first = new LegacyJoinSource(firstTable, firstAlias, LegacyJoinKind.Inner, false, string.Empty, []);
        var joins = new List<LegacyJoinSource>();

        while (TryReadLegacyJoin(sql, ref position, end, out var join))
        {
            joins.Add(join);
        }

        return (first, joins);
    }

    /// <summary>
    /// Reads the next join of a legacy FROM clause into <paramref name="join"/>: a comma join, or
    /// <c>[NATURAL] [LEFT|RIGHT|FULL|INNER|CROSS] [OUTER] JOIN table [alias] [ON condition | USING (columns)]</c>.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="position">The scan position; advanced past the join.</param>
    /// <param name="end">The end of the FROM clause.</param>
    /// <param name="join">The join read.</param>
    /// <returns><see langword="false"/> when no join starts at <paramref name="position"/>.</returns>
    private static bool TryReadLegacyJoin(string sql, ref int position, int end, out LegacyJoinSource join)
    {
        join = null!;
        SkipLegacyWhitespace(sql, ref position, end);
        if (position >= end)
        {
            return false;
        }

        if (sql[position] == ',')
        {
            position++;
            var (table, alias) = ReadLegacyTable(sql, ref position, end);
            join = new LegacyJoinSource(table, alias, LegacyJoinKind.Cross, false, string.Empty, []);
            return true;
        }

        bool isNatural = MatchLegacyWord(sql, ref position, end, NaturalKeyword);
        var kind = ReadLegacyJoinKind(sql, ref position, end);
        var (tableName, aliasName) = ReadLegacyTable(sql, ref position, end);
        var (onClause, usingColumns) = ReadLegacyJoinConstraint(sql, ref position, end, isNatural);
        join = new LegacyJoinSource(tableName, aliasName, kind, isNatural, onClause, usingColumns);
        return true;
    }

    /// <summary>Reads the join type at <paramref name="position"/>: JOIN, or a type word with optional OUTER and JOIN.</summary>
    /// <param name="sql">The statement.</param>
    /// <param name="position">The scan position; advanced past the join type.</param>
    /// <param name="end">The end of the FROM clause.</param>
    /// <returns>The join kind.</returns>
    private static LegacyJoinKind ReadLegacyJoinKind(string sql, ref int position, int end)
    {
        var word = PeekLegacyWord(sql, position, end, out int afterWord);
        if (word is not null && word.Equals("JOIN", StringComparison.OrdinalIgnoreCase))
        {
            position = afterWord;
            return LegacyJoinKind.Inner;
        }

        if (word is not null && LegacyJoinKindOf(word) is { } kind)
        {
            position = afterWord;
            MatchLegacyWord(sql, ref position, end, "OUTER");
            if (!MatchLegacyWord(sql, ref position, end, "JOIN"))
            {
                throw new InvalidOperationException($"Expected JOIN after {word} in FROM clause");
            }

            return kind;
        }

        throw new InvalidOperationException(
            $"Cannot parse FROM clause in JOIN query near '{sql[position..Math.Min(end, position + 24)].Trim()}'");
    }

    /// <summary>Reads the ON or USING clause of a join, when present. A NATURAL join may not carry one (SQLite's message).</summary>
    /// <param name="sql">The statement.</param>
    /// <param name="position">The scan position; advanced past the constraint.</param>
    /// <param name="end">The end of the FROM clause.</param>
    /// <param name="isNatural">Whether the join is NATURAL.</param>
    /// <returns>The ON condition text and the USING columns (both empty when the join has neither).</returns>
    private static (string OnClause, List<string> UsingColumns) ReadLegacyJoinConstraint(
        string sql, ref int position, int end, bool isNatural)
    {
        if (isNatural)
        {
            if (MatchLegacyWord(sql, ref position, end, "ON") ||
                MatchLegacyWord(sql, ref position, end, UsingKeyword))
            {
                throw new InvalidOperationException("a NATURAL join may not have an ON or USING clause");
            }

            return (string.Empty, []);
        }

        if (MatchLegacyWord(sql, ref position, end, "ON"))
        {
            return (ReadLegacyOnClause(sql, ref position, end), []);
        }

        if (MatchLegacyWord(sql, ref position, end, UsingKeyword))
        {
            return (string.Empty, ReadLegacyUsingColumns(sql, ref position, end));
        }

        return (string.Empty, []);
    }

    /// <summary>Consumes the word <paramref name="keyword"/> at <paramref name="position"/> when it is next; false otherwise.</summary>
    /// <param name="sql">The statement.</param>
    /// <param name="position">The scan position; advanced past the keyword when it matches.</param>
    /// <param name="end">The end of the FROM clause.</param>
    /// <param name="keyword">The word to match, without case.</param>
    /// <returns><see langword="true"/> when the word was consumed.</returns>
    private static bool MatchLegacyWord(string sql, ref int position, int end, string keyword)
    {
        var word = PeekLegacyWord(sql, position, end, out int afterWord);
        if (word is null || !word.Equals(keyword, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        position = afterWord;
        return true;
    }

    /// <summary>Map a join-type word to its kind: LEFT, RIGHT, FULL, INNER or CROSS; null for any other word.</summary>
    /// <param name="word">The word to map.</param>
    /// <returns>The join kind, or <see langword="null"/>.</returns>
    private static LegacyJoinKind? LegacyJoinKindOf(string word) => word.ToUpperInvariant() switch
    {
        "LEFT" => LegacyJoinKind.Left,
        RightKeyword => LegacyJoinKind.Right,
        "FULL" => LegacyJoinKind.Full,
        InnerKeyword => LegacyJoinKind.Inner,
        CrossKeyword => LegacyJoinKind.Cross,
        _ => null,
    };

    /// <summary>Reads a table name and its optional alias (<c>AS name</c> or a bare word that is not a clause keyword).</summary>
    /// <param name="sql">The statement.</param>
    /// <param name="position">The scan position; advanced past the table and its alias.</param>
    /// <param name="end">The end of the FROM clause.</param>
    /// <returns>The table name and the alias (the table name when no alias is written).</returns>
    private static (string Table, string Alias) ReadLegacyTable(string sql, ref int position, int end)
    {
        var table = ReadLegacyTableName(sql, ref position, end)
            ?? throw new InvalidOperationException("Cannot parse FROM clause in JOIN query");
        var alias = table;

        var word = PeekLegacyWord(sql, position, end, out int afterWord);
        if (word is not null && word.Equals("AS", StringComparison.OrdinalIgnoreCase))
        {
            position = afterWord;
            alias = ReadLegacyIdentifier(sql, ref position, end)
                ?? throw new InvalidOperationException("Expected an alias after AS in FROM clause");
        }
        else if (word is not null && !IsJoinKeyword(word))
        {
            position = afterWord;
            alias = word;
        }

        return (table, alias);
    }

    /// <summary>Skips whitespace in <paramref name="sql"/> up to <paramref name="end"/>.</summary>
    /// <param name="sql">The statement.</param>
    /// <param name="position">The scan position; advanced past the whitespace.</param>
    /// <param name="end">The end of the FROM clause.</param>
    private static void SkipLegacyWhitespace(string sql, ref int position, int end)
    {
        while (position < end && char.IsWhiteSpace(sql[position]))
        {
            position++;
        }
    }

    /// <summary>The word at <paramref name="position"/> without consuming it, with the index just after it.</summary>
    /// <param name="sql">The statement.</param>
    /// <param name="position">The scan position (whitespace before the word is skipped).</param>
    /// <param name="end">The end of the FROM clause.</param>
    /// <param name="afterWord">The index after the word, or after the skipped whitespace when there is none.</param>
    /// <returns>The word, or <see langword="null"/> when no identifier starts there.</returns>
    private static string? PeekLegacyWord(string sql, int position, int end, out int afterWord)
    {
        SkipLegacyWhitespace(sql, ref position, end);
        int start = position;
        while (position < end && IsLegacyWordCharacter(sql[position]))
        {
            position++;
        }

        afterWord = position;
        return position > start ? sql[start..position] : null;
    }

    /// <summary>Reads the word at <paramref name="position"/>, advancing past it and the whitespace before it.</summary>
    /// <param name="sql">The statement.</param>
    /// <param name="position">The scan position; advanced past the word.</param>
    /// <param name="end">The end of the FROM clause.</param>
    /// <returns>The word, or <see langword="null"/> when no identifier starts there.</returns>
    private static string? ReadLegacyWord(string sql, ref int position, int end)
    {
        var word = PeekLegacyWord(sql, position, end, out int afterWord);
        if (word is not null)
        {
            position = afterWord;
        }

        return word;
    }

    /// <summary>Whether a character can appear in a bare identifier of the legacy join path.</summary>
    /// <param name="c">The character.</param>
    /// <returns><see langword="true"/> for a letter, digit or underscore.</returns>
    private static bool IsLegacyWordCharacter(char c) => char.IsLetterOrDigit(c) || c == '_';

    /// <summary>
    /// Reads a table name of the legacy join path: an identifier, or a schema-qualified name whose parts are each bare
    /// or quoted, returned as the flat name the table is registered under (issue #874).
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="position">The scan position; advanced past the name.</param>
    /// <param name="end">The end of the FROM clause.</param>
    /// <returns>The name, or <see langword="null"/> when no identifier starts there.</returns>
    private static string? ReadLegacyTableName(string sql, ref int position, int end)
    {
        SkipLegacyWhitespace(sql, ref position, end);
        var parts = new List<QualifiedName.NamePart>(2);
        int after = position < end ? QualifiedName.ReadParts(sql.AsSpan(0, end), position, parts) : position;
        if (parts.Count < 2)
        {
            return ReadLegacyIdentifier(sql, ref position, end);
        }

        position = after;
        return QualifiedName.Join(parts, parts.Count);
    }

    /// <summary>
    /// Reads an identifier of the legacy join path: a bare word, or a quoted name (<c>"x"</c>, <c>`x`</c>, <c>[x]</c>)
    /// returned without its quotes.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="position">The scan position; advanced past the identifier.</param>
    /// <param name="end">The end of the FROM clause.</param>
    /// <returns>The name, or <see langword="null"/> when no identifier starts there.</returns>
    private static string? ReadLegacyIdentifier(string sql, ref int position, int end)
    {
        SkipLegacyWhitespace(sql, ref position, end);
        if (position >= end)
        {
            return null;
        }

        char c = sql[position];
        if (c is '"' or '`' or '[')
        {
            int quotedEnd = QuotedEnd(sql, position);
            if (quotedEnd < 0)
            {
                return null;
            }

            var name = sql[(position + 1)..(quotedEnd - 1)];
            position = quotedEnd;
            return name;
        }

        return ReadLegacyWord(sql, ref position, end);
    }

    /// <summary>
    /// Whether a join construct starts at <paramref name="position"/>: JOIN, NATURAL JOIN, or a join-type word with an
    /// optional OUTER before JOIN. LEFT(name, 1) is a function call, not a join: the word after LEFT is not JOIN.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="position">The position to test.</param>
    /// <param name="end">The end of the FROM clause.</param>
    /// <returns><see langword="true"/> when a join starts there.</returns>
    private static bool LegacyJoinFollows(string sql, int position, int end)
    {
        var word = PeekLegacyWord(sql, position, end, out int afterWord);
        if (word is null)
        {
            return false;
        }

        if (word.Equals("JOIN", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (word.Equals(NaturalKeyword, StringComparison.OrdinalIgnoreCase))
        {
            return LegacyJoinFollows(sql, afterWord, end);
        }

        if (LegacyJoinKindOf(word) is null)
        {
            return false;
        }

        var next = PeekLegacyWord(sql, afterWord, end, out int afterOuter);
        if (next is not null && next.Equals("OUTER", StringComparison.OrdinalIgnoreCase))
        {
            afterWord = afterOuter;
        }

        var joinWord = PeekLegacyWord(sql, afterWord, end, out _);
        return joinWord is not null && joinWord.Equals("JOIN", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Reads an ON condition for the legacy join path: from <paramref name="position"/> to the next top-level comma or
    /// join that starts a following source, outside string literals and parentheses. Quoted identifiers and literals are
    /// copied as they are, so a keyword inside one does not end the condition.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="position">The scan position; advanced to the end of the condition.</param>
    /// <param name="end">The end of the FROM clause.</param>
    /// <returns>The condition text, trimmed.</returns>
    private static string ReadLegacyOnClause(string sql, ref int position, int end)
    {
        int start = position;
        int depth = 0;
        while (position < end && !LegacyOnClauseEndsAt(sql, position, end, ref depth, out int nextPosition))
        {
            position = nextPosition;
        }

        return sql[start..position].Trim();
    }

    /// <summary>
    /// Steps over one atom of a legacy ON condition at <paramref name="position"/> — a literal, a quoted identifier, a
    /// parenthesis, a word or a single character — and reports whether the condition ends there (at a top-level comma,
    /// an unclosed quote or the join that starts the next source).
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="position">The current position.</param>
    /// <param name="end">The end of the FROM clause.</param>
    /// <param name="depth">The parenthesis depth so far.</param>
    /// <param name="nextPosition">The position after the atom, or <paramref name="position"/> when the condition ends.</param>
    /// <returns><see langword="true"/> when the condition ends at <paramref name="position"/>.</returns>
    private static bool LegacyOnClauseEndsAt(
        string sql, int position, int end, ref int depth, out int nextPosition)
    {
        char c = sql[position];
        nextPosition = position + 1;
        if (c is '\'' or '"' or '`' or '[')
        {
            int atomEnd = LegacyQuotedAtomEnd(sql, position);
            if (atomEnd < 0)
            {
                nextPosition = position;
                return true;
            }

            nextPosition = atomEnd;
            return false;
        }

        if (c == '(')
        {
            depth++;
            return false;
        }

        if (c == ')')
        {
            depth = Math.Max(0, depth - 1);
            return false;
        }

        if (depth != 0)
        {
            return false;
        }

        if (c == ',')
        {
            nextPosition = position;
            return true;
        }

        return (char.IsLetter(c) || c == '_') && LegacyOnWordEndsAt(sql, position, end, out nextPosition);
    }

    /// <summary>
    /// Steps over the word of a legacy ON condition at <paramref name="position"/> and reports whether it starts the
    /// join of the next source (which ends the condition).
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="position">The position of the word.</param>
    /// <param name="end">The end of the FROM clause.</param>
    /// <param name="nextPosition">The position after the word, or <paramref name="position"/> when a join starts there.</param>
    /// <returns><see langword="true"/> when the condition ends at <paramref name="position"/>.</returns>
    private static bool LegacyOnWordEndsAt(string sql, int position, int end, out int nextPosition)
    {
        if (LegacyJoinFollows(sql, position, end))
        {
            nextPosition = position;
            return true;
        }

        int wordEnd = position;
        while (wordEnd < end && IsLegacyWordCharacter(sql[wordEnd]))
        {
            wordEnd++;
        }

        nextPosition = wordEnd;
        return false;
    }

    /// <summary>
    /// The index just after the string literal or quoted identifier that opens at <paramref name="position"/>; -1 when
    /// it is not closed.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="position">The position of the opening quote.</param>
    /// <returns>The index after the closing quote, or -1.</returns>
    private static int LegacyQuotedAtomEnd(string sql, int position)
    {
        char c = sql[position];
        return c == '\'' ? SqlLiteralScanner.SkipLiteral(sql, position) : QuotedEnd(sql, position);
    }

    /// <summary>Reads the column list of a USING clause for the legacy join path: <c>(col, …)</c>, after USING.</summary>
    /// <param name="sql">The statement.</param>
    /// <param name="position">The scan position; advanced past the closing parenthesis.</param>
    /// <param name="end">The end of the FROM clause.</param>
    /// <returns>The column names in the list.</returns>
    private static List<string> ReadLegacyUsingColumns(string sql, ref int position, int end)
    {
        SkipLegacyWhitespace(sql, ref position, end);
        if (position >= end || sql[position] != '(')
        {
            throw new InvalidOperationException("Expected ( after USING in JOIN clause");
        }

        position++;
        var columns = new List<string>();
        while (true)
        {
            var column = ReadLegacyIdentifier(sql, ref position, end)
                ?? throw new InvalidOperationException("Expected a column name in USING column list");
            columns.Add(column);
            SkipLegacyWhitespace(sql, ref position, end);
            if (position < end && sql[position] == ',')
            {
                position++;
                continue;
            }

            break;
        }

        if (position >= end || sql[position] != ')')
        {
            throw new InvalidOperationException("Expected ) after USING column list");
        }

        position++;

        var next = PeekLegacyWord(sql, position, end, out _);
        if (next is not null && next.Equals("ON", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("a USING clause may not be followed by ON");
        }

        return columns;
    }

    /// <summary>
    /// Builds the condition of a NATURAL or USING join in the legacy join path from its resolved column pairs: every
    /// pair must hold an equal, non-NULL value on both sides, as SQLite compares join columns.
    /// </summary>
    /// <param name="pairs">The resolved column pairs of the join.</param>
    /// <param name="leftRowsAreBare">
    /// Whether the left rows still carry bare column names (the first join) rather than alias-qualified ones (a chained
    /// join, whose rows the previous join already prefixed).
    /// </param>
    /// <returns>The condition evaluator.</returns>
    private static Func<Dictionary<string, object>, Dictionary<string, object>, bool> BuildColumnEqualityJoinCondition(
        List<JoinColumns.Pair> pairs, bool leftRowsAreBare)
    {
        if (pairs.Count == 0)
        {
            return static (_, _) => true;
        }

        return (leftRow, rightRow) =>
        {
            foreach (var pair in pairs)
            {
                var leftKey = leftRowsAreBare ? pair.LeftColumn : $"{pair.LeftAlias}.{pair.LeftColumn}";
                var leftValue = LookupColumnValue(leftRow, leftKey);
                var rightValue = LookupColumnValue(rightRow, pair.RightColumn);
                if (leftValue is null or DBNull || rightValue is null or DBNull ||
                    !SqlScalarExpression.TryCompareWithAffinity(
                        leftValue, SqlScalarExpression.InferAffinityFromValue(leftValue),
                        rightValue, SqlScalarExpression.InferAffinityFromValue(rightValue),
                        false, out var comparison) || comparison != 0)
                {
                    return false;
                }
            }

            return true;
        };
    }

    /// <summary>A row's value for a column key, matched without case (a table's scan may key its columns in any casing).</summary>
    /// <param name="row">The row to look in.</param>
    /// <param name="key">The column key.</param>
    /// <returns>The value, or <see langword="null"/> when the row has no such column.</returns>
    private static object? LookupColumnValue(Dictionary<string, object> row, string key)
    {
        if (row.TryGetValue(key, out var value))
        {
            return value;
        }

        foreach (var (existing, existingValue) in row)
        {
            if (string.Equals(existing, key, StringComparison.OrdinalIgnoreCase))
            {
                return existingValue;
            }
        }

        return null;
    }

    /// <summary>
    /// Whether the FROM clause of <paramref name="sql"/> names more than one source with a top-level comma (a comma
    /// join: <c>FROM a, b</c>). Commas inside a function call, a subquery or a string literal do not count.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <returns><see langword="true"/> when the FROM clause holds a top-level comma.</returns>
    private static bool HasCommaJoinInFromClause(string sql)
    {
        int from = IndexOfTopLevelKeyword(sql, SqlConstants.FROM, 0);
        if (from < 0)
        {
            return false;
        }

        int start = from + SqlConstants.FROM.Length;
        int end = FirstTopLevelKeyword(
            sql, start, WhereKeyword, GroupKeyword, HavingKeyword, OrderKeyword, SqlConstants.LIMIT, SqlConstants.OFFSET, "UNION", "INTERSECT", "EXCEPT");
        if (end < 0)
        {
            end = sql.Length;
        }

        int depth = 0;
        int i = start;
        while (i < end)
        {
            char c = sql[i];
            if (c is '\'' or '"' or '`' or '[')
            {
                int atomEnd = LegacyQuotedAtomEnd(sql, i);
                if (atomEnd < 0)
                {
                    return false;
                }

                i = atomEnd;
                continue;
            }

            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth = Math.Max(0, depth - 1);
            }
            else if (c == ',' && depth == 0)
            {
                return true;
            }

            i++;
        }

        return false;
    }

    /// <summary>
    /// Words the JOIN path searches for, so a quoted identifier spelled like one keeps its quotes. Frozen with
    /// the same comparer (audit #9, 2026-12-16); the unquote scan reads it through the span alternate lookup so a
    /// bracketed identifier is no longer materialised as a string just to be tested.
    /// </summary>
    private static readonly FrozenSet<string> JoinClauseKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        SelectKeyword, "FROM", WhereKeyword, "JOIN", InnerKeyword, "LEFT", RightKeyword, "FULL", CrossKeyword, "OUTER", "ON", "AS",
        NaturalKeyword, UsingKeyword,
        "AND", "OR", "NOT", OrderKeyword, "BY", GroupKeyword, HavingKeyword, "LIMIT", SqlConstants.OFFSET, "UNION", DistinctKeyword,
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The quote characters <see cref="UnquoteSimpleIdentifiers"/> rewrites, as a static
    /// <see cref="SearchValues{T}"/> (audit #9): the collection expression it replaces allocated a fresh
    /// <c>char[2]</c> on every DML statement, including the ones with nothing to unquote.
    /// </summary>
    private static readonly SearchValues<char> UnquoteTriggerChars = SearchValues.Create("[`".AsSpan());

    /// <summary>
    /// Removes the quotes from identifiers that need none: <c>[name]</c> and <c>`name`</c> become
    /// <c>name</c> when the name is a letter or underscore followed by letters, digits or underscores. String literals
    /// in single quotes are copied unchanged. A name that needs its quotes stays quoted: one with a space or other
    /// character, and one that is a keyword this method's caller searches for (<c>[order]</c> would read as
    /// <c>ORDER BY</c>). A bracketed number such as the vector literal <c>[5]</c> is not an identifier and is
    /// kept. Double quotes are left alone: this parser reads <c>"text"</c> as a string value elsewhere, so unquoting it
    /// could turn a value into a column name.
    /// </summary>
    /// <param name="sql">The statement text.</param>
    /// <returns>The statement with simple identifiers unquoted.</returns>
    internal static string UnquoteSimpleIdentifiers(string sql)
    {
        if (sql.AsSpan().IndexOfAny(UnquoteTriggerChars) < 0)
        {
            return sql;
        }

        var builder = new System.Text.StringBuilder(sql.Length);
        int i = 0;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (c == '\'')
            {
                int end = SqlLiteralScanner.SkipLiteral(sql, i);
                if (end < 0)
                {
                    builder.Append(sql, i, sql.Length - i);
                    break;
                }

                builder.Append(sql, i, end - i);
                i = end;
                continue;
            }

            char close = c switch { '[' => ']', '`' => '`', _ => '\0' };
            if (close != '\0')
            {
                int end = sql.IndexOf(close, i + 1);
                if (end > i + 1 && IsSimpleIdentifier(sql.AsSpan(i + 1, end - i - 1)))
                {
                    builder.Append(sql, i + 1, end - i - 1);
                    i = end + 1;
                    continue;
                }
            }

            builder.Append(c);
            i++;
        }

        return builder.ToString();

        static bool IsSimpleIdentifier(ReadOnlySpan<char> name)
        {
            if (!(char.IsAsciiLetter(name[0]) || name[0] == '_') ||
                JoinClauseKeywords.GetAlternateLookup<ReadOnlySpan<char>>().Contains(name))
            {
                return false;
            }

            foreach (char ch in name)
            {
                if (!(char.IsAsciiLetterOrDigit(ch) || ch == '_'))
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>
    /// The rows with each duplicate after its first removed, as SELECT DISTINCT keeps them: two rows are the same when
    /// every value is, a NULL equal to a NULL and 1 equal to 1.0 but not to '1'.
    /// </summary>
    internal static List<Dictionary<string, object>> RemoveDuplicateRows(List<Dictionary<string, object>> rows)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return [.. rows.Where(row => seen.Add(DistinctRowKey(row)))];
    }

    /// <summary>
    /// Removes duplicate rows, comparing a column's text with the column's declared collation: over a NOCASE column,
    /// SELECT DISTINCT keeps one of 'b' and 'B', as SQLite does.
    /// </summary>
    /// <param name="rows">The projected rows.</param>
    /// <param name="collationOf">The declared collation of an output column, by its name.</param>
    private static List<Dictionary<string, object>> RemoveDuplicateRows(
        List<Dictionary<string, object>> rows, Func<string, CollationType> collationOf)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return [.. rows.Where(row => seen.Add(string.Join('\u0001', row.Select(column => column.Value is string text
            ? "s" + AggregateValues.Collated(text, collationOf(column.Key))
            : DistinctValueKey(column.Value)))))];
    }

    /// <summary>Whether a select list starts with the word DISTINCT.</summary>
    internal static bool StartsWithDistinct(string selectClause) =>
        selectClause.Length > 8 && selectClause.StartsWith(DistinctKeyword, StringComparison.OrdinalIgnoreCase) && char.IsWhiteSpace(selectClause[8]);

    /// <summary>
    /// The columns of a select list that names only bare column references (issue #932): <c>a</c>, <c>t.a</c>,
    /// <c>a, b</c>. A list that holds <c>*</c>, an alias, a function call, a quoted or expression item, or anything else
    /// is not a bare column list and yields <see langword="false"/> — the covered read then leaves the statement to the
    /// general projection.
    /// </summary>
    /// <param name="selectClause">The text between SELECT and FROM.</param>
    /// <param name="columns">The column names, in select-list order, when the method returns <see langword="true"/>.</param>
    /// <returns><see langword="true"/> when every select item is a bare column name.</returns>
    private static bool TryParseBareSelectColumns(string selectClause, out List<string> columns)
    {
        columns = [];
        if (string.IsNullOrWhiteSpace(selectClause))
        {
            return false;
        }

        foreach (var item in SqlInPredicate.SplitTopLevelComma(selectClause))
        {
            var token = item.Trim();
            if (token.Length == 0)
            {
                return false;
            }

            var dot = token.LastIndexOf('.');
            if (dot >= 0)
            {
                token = token[(dot + 1)..].Trim();
            }

            if (!DataStructures.SimpleSelectPlan.IsSimpleIdentifier(token))
            {
                return false;
            }

            columns.Add(token);
        }

        return columns.Count > 0;
    }

    /// <summary>A key equal for two projected rows that SELECT DISTINCT counts as the same: NULLs equal, 1 and '1' not.</summary>
    internal static string DistinctRowKey(Dictionary<string, object> row) =>
        string.Join('\u0001', row.Values.Select(DistinctValueKey));

    /// <summary>The key of one value of a projected row, as <see cref="DistinctRowKey"/> compares it.</summary>
    private static string DistinctValueKey(object? value) => value switch
    {
        null or DBNull => "\u0000",
        string text => "s" + text,
        byte[] blob => "b" + Convert.ToBase64String(blob),
        int or long or short or byte or double or float or decimal => "n" + Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture).ToString("R", System.Globalization.CultureInfo.InvariantCulture),
        _ => "o" + Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture),
    };

    /// <summary>
    /// Projects joined rows to match SELECT column aliases.
    /// Handles: "o.id as order_id", "p.method", "c.name", "*", "o.*", and computed items ("o.id * 10 AS x",
    /// "upper(c.name)", "min(a.id, b.aid)"), which are evaluated per row by <see cref="SqlScalarExpression"/> and
    /// named by their alias, or by their text as SQLite names them. Up to now the list was split at every comma, so
    /// <c>min(a.id, b.aid)</c> became two items, and every item was looked up as a column: a computed one answered
    /// NULL, or its own text when it held a string literal.
    /// </summary>
    private static List<Dictionary<string, object>> ProjectColumns(
        List<Dictionary<string, object>> rows, string selectClause)
    {
        // Parse column expressions
        var columns = SqlInPredicate.SplitTopLevelComma(selectClause);
        var projections = new List<(string sourceExpr, string bareName, string? qualifier, string? explicitAlias)>();
        var computed = new Dictionary<int, SqlScalarExpression.Node>();
        var stars = new HashSet<int>();

        foreach (var col in columns)
        {
            var trimmed = col.Trim();

            // `o.*`: every column of that source, by its bare name.
            if (trimmed.EndsWith(".*", StringComparison.Ordinal) && IsPlainColumnReference(trimmed[..^2]))
            {
                stars.Add(projections.Count);
                projections.Add((trimmed[..^2].Trim('`', '"', '[', ']'), string.Empty, null, null));
                continue;
            }

            // A computed item or a literal, with or without an alias. A literal is evaluated too, so 'it''s' and 0x10 read
            // as SQLite reads them.
            var (computedText, computedAlias) = SplitSelectItemAlias(trimmed);
            computedText = computedText.Trim();
            if (!IsPlainColumnReference(computedText) &&
                SqlScalarExpression.TryParse(computedText, out var node) && !SqlScalarExpression.IsColumn(node))
            {
                computed[projections.Count] = node;
                projections.Add((computedText, computedAlias ?? computedText, null, computedAlias));
                continue;
            }

            // "expr AS alias" or "expr alias"; the alias may be quoted (AS "w x"), which the word-only pattern used here
            // did not read, so the item matched no column.
            if (computedAlias is not null)
            {
                var expr = computedText;
                var alias = computedAlias;
                var qualifier = expr.Contains('.', StringComparison.Ordinal)
                    ? expr[..expr.LastIndexOf('.')].Trim('`', '"', '[', ']')
                    : null;
                projections.Add((
                    sourceExpr: expr,
                    bareName: ExtractBareColumn(expr),
                    qualifier,
                    explicitAlias: alias));
            }
            else
            {
                // SQL-compatible default: unaliased column expressions project to bare column name.
                // Example: SELECT c.name => output key "name".
                var qualifier = trimmed.Contains('.', StringComparison.Ordinal)
                    ? trimmed[..trimmed.LastIndexOf('.')].Trim('`', '"', '[', ']')
                    : null;
                projections.Add((
                    sourceExpr: trimmed,
                    bareName: ExtractBareColumn(trimmed),
                    qualifier,
                    explicitAlias: null));
            }
        }

        ProjectionKeyNameNormalizer.ThrowIfExplicitAliasCollisions(
            projections.Select(static p => p.explicitAlias));

        var outputNameCounts = ProjectionKeyNameNormalizer.BuildDuplicateCounts(
            projections.Where(static p => string.IsNullOrWhiteSpace(p.explicitAlias) && p.bareName.Length > 0).Select(static p => p.bareName));

        var result = new List<Dictionary<string, object>>(rows.Count);
        foreach (var row in rows)
        {
            var projected = new Dictionary<string, object>(projections.Count, StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < projections.Count; index++)
            {
                var (sourceExpr, bareName, qualifier, explicitAlias) = projections[index];
                if (stars.Contains(index))
                {
                    var prefix = sourceExpr + ".";
                    foreach (var (key, value) in row)
                    {
                        if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        {
                            ProjectionKeyNameNormalizer.AddColumn(projected, key[prefix.Length..], value ?? DBNull.Value);
                        }
                    }

                    continue;
                }

                if (computed.TryGetValue(index, out var node))
                {
                    ProjectionKeyNameNormalizer.AddColumn(projected, bareName, SqlScalarExpression.Evaluate(node, row) ?? DBNull.Value);
                    continue;
                }

                var outputName = ProjectionKeyNameNormalizer.ResolveOutputName(
                    bareName,
                    qualifier,
                    explicitAlias,
                    outputNameCounts);
                if (string.IsNullOrWhiteSpace(explicitAlias) &&
                    Constants.PersistenceConstants.IsVirtualRowIdColumnName(bareName))
                {
                    outputName = "rowid";
                }

                // A literal project is a value, not a column (`SELECT 1`, `'x'`, `NULL`).
                var literal = IsLiteralProjection(sourceExpr);
                var val = literal ? ParseLiteralScalarValue(sourceExpr) : FindValue(row, sourceExpr);

                // SQLite refuses a name it cannot resolve ("no such column: b") instead of projecting a blank column, and a
                // view is where a caller most often asks for the wrong one: it is expanded as a derived table, so its rows
                // carry only the columns the view projects.
                if (val is null && row.Count > 0 && !literal &&
                    IsPlainColumnReference(sourceExpr) && !RowHasKey(row, sourceExpr))
                {
                    throw new InvalidOperationException($"no such column: {bareName}");
                }

                ProjectionKeyNameNormalizer.AddColumn(projected, outputName, val ?? DBNull.Value);
            }

            result.Add(projected);
        }

        return result;
    }

    /// <summary>
    /// Whether an expression is a plain column reference — a bare or qualified identifier — rather than a computed value.
    /// Only those are checked against the row (a computed item legitimately has no column of its own).
    /// </summary>
    /// <param name="sourceExpr">The SELECT-list item's source text.</param>
    internal static bool IsPlainColumnReference(string sourceExpr)
    {
        var text = sourceExpr.Trim();
        if (text.Length == 0)
        {
            return false;
        }

        // An unquoted identifier starts with a letter or an underscore. A digit-leading token is a literal (`SELECT 1`),
        // and treating it as a column name refused a legal projection as "no such column: 1".
        if (!char.IsLetter(text[0]) && text[0] != '_')
        {
            return false;
        }

        return text.All(c => char.IsLetterOrDigit(c) || c is ('_' or '.' or '"' or '`' or '[' or ']'));
    }

    /// <summary>
    /// Whether a SELECT-list item's source text is a literal value rather than a column, a call or an expression.
    /// </summary>
    /// <param name="sourceExpr">The item's source text.</param>
    /// <remarks>
    /// Both projection paths need this: a literal is a value with no column to resolve against a row. <c>SELECT 1</c>
    /// (EF Core projects it for an <c>EXISTS</c> check) used to be written out as <c>NULL</c> by the simple path and, once
    /// the "no such column" rule landed, refused outright by the derived-table path.
    /// </remarks>
    internal static bool IsLiteralProjection(string sourceExpr)
    {
        var text = sourceExpr.Trim();
        if (text.Length == 0)
        {
            return false;
        }

        // The whole text must be the one literal: `'sum(' || b.v` and `-a.id` start like one and are expressions, which
        // were written out as their own text.
        if (text[0] == '\'')
        {
            return SqlLiteralScanner.SkipLiteral(text, 0) == text.Length;
        }

        if (char.IsDigit(text[0]) || text[0] is '-' or '+' or '.')
        {
            var number = text.TrimStart('-', '+').TrimStart();
            return double.TryParse(number, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _) ||
                   (number.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && number.Length > 2 && number[2..].All(char.IsAsciiHexDigit));
        }

        return text.Equals("NULL", StringComparison.OrdinalIgnoreCase) ||
               text.Equals("TRUE", StringComparison.OrdinalIgnoreCase) ||
               text.Equals("FALSE", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether a row can resolve <paramref name="key"/> — the same resolution <see cref="FindValue"/> performs, asked as a
    /// membership question so a column whose value is <c>NULL</c> is not mistaken for a column that does not exist.
    /// </summary>
    /// <param name="row">The row.</param>
    /// <param name="key">The bare or qualified column reference.</param>
    internal static bool RowHasKey(Dictionary<string, object> row, string key)
    {
        if (row.ContainsKey(key))
        {
            return true;
        }

        var bare = ExtractBareColumn(key);
        return row.ContainsKey(bare) ||
               row.Keys.Any(existing => existing.EndsWith("." + bare, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Builds a condition evaluator from an ON clause like "p.order_id = o.id".
    /// Supports composite key joins with conjunctions, e.g.
    /// "o.TenantId = o1.TenantId AND o.OrderNumber = o1.OrderNumber", and any other condition the shared scalar
    /// evaluator reads: <c>b.v &lt;&gt; 'p'</c>, <c>a.id &lt; b.aid</c>, LIKE, IN, IS, BETWEEN, OR, parentheses,
    /// arithmetic and functions.
    /// </summary>
    /// <remarks>
    /// Every condition is evaluated by the shared scalar evaluator over one row holding both sides' columns, qualified
    /// by their aliases. The old fast path for <c>operand = operand</c> conjunctions compared each side's value in both
    /// orientations against either row and fell back to a bare column name on the wrong row, so a self-join
    /// (<c>FROM a x JOIN a y ON y.b_id = x.id</c>) also compared x's b_id with y's id and matched rows SQLite does not.
    /// </remarks>
    /// <param name="onClause">The ON condition.</param>
    /// <param name="leftAlias">The left rows' alias, or <see langword="null"/> when their keys are already qualified.</param>
    /// <param name="rightAlias">The right rows' alias.</param>
    private static Func<Dictionary<string, object>, Dictionary<string, object>, bool> BuildOnCondition(
        string onClause, string? leftAlias, string rightAlias) =>
        BuildEvaluatedOnCondition(onClause, leftAlias, rightAlias);

    /// <summary>
    /// The index after a quoted part that opens at <paramref name="start"/>: a string literal (<c>'it''s'</c>) or a quoted
    /// identifier (<c>"x"</c>, <c>`x`</c>, <c>[x]</c>); -1 when it is not closed.
    /// </summary>
    internal static int QuotedEnd(string text, int start)
    {
        char open = text[start];
        if (open == '\'')
        {
            return SqlLiteralScanner.SkipLiteral(text, start);
        }

        int close = text.IndexOf(open == '[' ? ']' : open, start + 1);
        return close < 0 ? -1 : close + 1;
    }

    /// <summary>
    /// An ON condition answered by the shared scalar evaluator over one row holding both sides' columns, qualified by
    /// their aliases (<c>a.id</c>, <c>b.v</c>): comparisons, LIKE, IN, IS, BETWEEN, AND, OR, NOT, arithmetic and functions.
    /// A column that only one side declares is also exposed under its bare name, which is how SQLite resolves an
    /// unqualified name in an ON clause; a name both sides declare stays ambiguous and is reachable only qualified.
    /// </summary>
    private static Func<Dictionary<string, object>, Dictionary<string, object>, bool> BuildEvaluatedOnCondition(
        string onClause, string? leftAlias, string rightAlias)
    {
        if (!SqlScalarExpression.TryParse(onClause, out var predicate))
        {
            throw new InvalidOperationException($"Invalid ON clause: {onClause}");
        }

        return (leftRow, rightRow) =>
        {
            var pair = new Dictionary<string, object>(leftRow.Count + rightRow.Count, StringComparer.OrdinalIgnoreCase);
            var bareCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var bareValues = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

            AddJoinSideColumns(leftRow, leftAlias, pair, bareCounts, bareValues);
            AddJoinSideColumns(rightRow, rightAlias, pair, bareCounts, bareValues);

            foreach (var (bare, count) in bareCounts)
            {
                if (count == 1)
                {
                    pair[bare] = bareValues[bare];
                }
            }

            return SqlBooleanValue.IsTrue(SqlScalarExpression.Evaluate(predicate, pair));
        };
    }

    /// <summary>
    /// Adds one side of an ON condition to the merged pair row: each column under its alias-qualified key (as it
    /// already is when a chained join prefixed it), and its bare name to the counts that decide whether an unqualified
    /// name is unambiguous.
    /// </summary>
    /// <param name="row">The side's row.</param>
    /// <param name="alias">The side's alias, or <see langword="null"/> when its keys are already qualified.</param>
    /// <param name="pair">The merged pair row.</param>
    /// <param name="bareCounts">How many sides declare each bare column name.</param>
    /// <param name="bareValues">The value of each bare column name.</param>
    private static void AddJoinSideColumns(
        Dictionary<string, object> row,
        string? alias,
        Dictionary<string, object> pair,
        Dictionary<string, int> bareCounts,
        Dictionary<string, object> bareValues)
    {
        foreach (var (key, value) in row)
        {
            var hasDot = key.Contains('.', StringComparison.Ordinal);
            var qualified = alias is null || hasDot ? key : $"{alias}.{key}";
            pair[qualified] = value;

            var bare = hasDot ? key[(key.LastIndexOf('.') + 1)..] : key;
            bareCounts[bare] = bareCounts.GetValueOrDefault(bare) + 1;
            bareValues[bare] = value;
        }
    }

    private static string ExtractBareColumn(string expr)
    {
        var dot = expr.LastIndexOf('.');
        var col = dot >= 0 ? expr[(dot + 1)..] : expr;
        return col.Trim('`', '"', '[', ']');
    }

    private static object? FindValue(Dictionary<string, object> row, string key)
    {
        if (row.TryGetValue(key, out var v))
            return v;

        var dotIndex = key.LastIndexOf('.');
        var isQualifiedKey = dotIndex > 0;

        // Try bare column name for unqualified lookups.
        var bare = ExtractBareColumn(key);
        if (!isQualifiedKey && row.TryGetValue(bare, out v))
            return v;

        // A single-table scan keys its rows by bare column name, so `SELECT t.name FROM t` must resolve
        // `t.name` to `name`. (The suffix search below exists for joins, whose rows are keyed `alias.column`;
        // a plain `name` key is this table's own column and cannot be another table's phantom.)
        if (isQualifiedKey && row.TryGetValue(bare, out v))
            return v;

        // Try all keys ending with .col and pick best candidate.
        var suffixMatches = row
            .Where(kv => kv.Key.EndsWith("." + bare, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (suffixMatches.Count == 0)
            return null;

        // If caller requested a qualified key (alias.col), only accept a match
        // with the same qualifier. Do NOT fall back to another alias' column with
        // the same bare name (e.g. c0.Id for requested v.Id), which creates phantom
        // child rows for LEFT JOIN include materialization.
        if (isQualifiedKey)
        {
            var requestedQualifier = key[..dotIndex].Trim('`', '"', '[', ']');
            for (var i = suffixMatches.Count - 1; i >= 0; i--)
            {
                var candidateKey = suffixMatches[i].Key;
                var candidateDot = candidateKey.LastIndexOf('.');
                if (candidateDot > 0)
                {
                    var candidateQualifier = candidateKey[..candidateDot].Trim('`', '"', '[', ']');
                    if (string.Equals(candidateQualifier, requestedQualifier, StringComparison.OrdinalIgnoreCase))
                        return suffixMatches[i].Value;
                }
            }

            return null;
        }

        return suffixMatches[^1].Value;
    }

    private static bool IsJoinKeyword(string word) =>
        word.Equals("LEFT", StringComparison.OrdinalIgnoreCase) ||
        word.Equals(RightKeyword, StringComparison.OrdinalIgnoreCase) ||
        word.Equals(InnerKeyword, StringComparison.OrdinalIgnoreCase) ||
        word.Equals("FULL", StringComparison.OrdinalIgnoreCase) ||
        word.Equals(CrossKeyword, StringComparison.OrdinalIgnoreCase) ||
        word.Equals("JOIN", StringComparison.OrdinalIgnoreCase) ||
        word.Equals(NaturalKeyword, StringComparison.OrdinalIgnoreCase) ||
        word.Equals(UsingKeyword, StringComparison.OrdinalIgnoreCase) ||
        word.Equals("ON", StringComparison.OrdinalIgnoreCase) ||
        word.Equals(WhereKeyword, StringComparison.OrdinalIgnoreCase) ||
        word.Equals(GroupKeyword, StringComparison.OrdinalIgnoreCase) ||
        word.Equals(HavingKeyword, StringComparison.OrdinalIgnoreCase) ||
        word.Equals(OrderKeyword, StringComparison.OrdinalIgnoreCase) ||
        word.Equals("LIMIT", StringComparison.OrdinalIgnoreCase) ||
        word.Equals(SqlConstants.OFFSET, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The position of the first of <paramref name="keywords"/> at the top level of <paramref name="sql"/> from
    /// <paramref name="start"/>, outside string literals and parentheses; -1 when there is none.
    /// </summary>
    private static int FirstTopLevelKeyword(string sql, int start, params string[] keywords)
    {
        int first = -1;
        foreach (var keyword in keywords)
        {
            var position = IndexOfTopLevelKeyword(sql, keyword, start);
            if (position >= 0 && (first < 0 || position < first))
                first = position;
        }

        return first;
    }

    /// <summary>
    /// Evaluates WHERE clause against a joined row that has aliased columns with the engine's shared predicate
    /// evaluator (epic #989, step 1 follow-up).
    /// </summary>
    private static bool EvaluateJoinRowWhere(Dictionary<string, object> row, string where) =>
        SqlWhereEvaluator.MatchesRow(row, where);

    private static List<Dictionary<string, object>> ApplyJoinOrderBy(
        List<Dictionary<string, object>> rows, string orderClause)
    {
        var parts = orderClause.Split(',');
        // For simplicity, handle single ORDER BY column
        var firstOrder = parts[0].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (firstOrder.Length < 1) return rows;

        var colExpr = firstOrder[0];
        bool asc = firstOrder.Length < 2 || !firstOrder[1].Equals("DESC", StringComparison.OrdinalIgnoreCase);

        return asc
            ? [.. rows.OrderBy(r => FindValue(r, colExpr), NullSafeComparer.Instance)]
            : [.. rows.OrderByDescending(r => FindValue(r, colExpr), NullSafeComparer.Instance)];
    }

    /// <summary>
    /// Comparer that handles nulls and DBNull for ORDER BY on join results.
    /// </summary>
    private sealed class NullSafeComparer : IComparer<object?>
    {
        public static readonly NullSafeComparer Instance = new();
        public int Compare(object? x, object? y)
        {
            if (x is null or DBNull && y is null or DBNull) return 0;
            if (x is null or DBNull) return -1;
            if (y is null or DBNull) return 1;
            if (x is IComparable cx) return cx.CompareTo(y);
            return string.Compare(x.ToString(), y.ToString(), StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Executes <c>VACUUM</c> or <c>VACUUM &lt;table&gt;</c>.
    /// </summary>
    /// <param name="parts">Statement tokens.</param>
    /// <remarks>
    /// Directory-mode storage is one file per table and has no page-level fragmentation yet, so there is nothing to
    /// compact: the statement validates its optional table argument and succeeds, the way SQLite's <c>VACUUM;</c>
    /// succeeds once it has rewritten the file. It used to require a table name — so valid SQLite <c>VACUUM;</c>
    /// threw "VACUUM requires a table name" and a studio's maintenance button answered 500 — and it announced the
    /// result on stdout, which a server-side library must never do.
    /// </remarks>
    private void ExecuteVacuum(string sql)
    {
        // VACUUM [table]: the optional table is one identifier token, read from the statement text so a quoted name
        // ("my table", [t], `t`) resolves like the bare spelling (issue #778).
        var text = sql.AsSpan();
        if (!SqlIdentifierScanner.TrySkipKeyword(text, 0, "VACUUM", out int cursor)
            || !TryReadDdlIdentifier(text, cursor, out var tableName, out _))
        {
            return;
        }

        if (!tables.TryGetValue(tableName, out _))
        {
            throw new InvalidOperationException(SqlErrors.NoSuchTable(tableName));
        }
    }

    /// <summary>
    /// Executes UPDATE statement with RETURNING clause and change tracking support.
    /// </summary>
    private void ExecuteUpdate(string sql, IWAL? wal, AstExecutor? withExecutor = null)
    {
        if (isReadOnly)
            throw new ReadOnlyDatabaseException("Cannot update in readonly mode");

        LastChanges = 0;
        var returningColumns = TryExtractReturningColumns(sql, out var sqlWithoutReturning);

        // Parse UPDATE SQL: UPDATE table [[AS] alias] SET col=val WHERE condition
        // The trailing LIMIT of a row-limited UPDATE is the T-SQL spelling's internal form (issue #941), so only the
        // T-SQL profile reads it; another profile still refuses the leftover text.
        var updateTarget = SqlDmlTarget.ParseUpdate(sqlWithoutReturning, allowRowLimit: IsTSqlProfile);

        var tableName = SqlIdentifierScanner.IdentifierText(updateTarget.TableToken.AsSpan()).Trim('\'');
        if (!tables.TryGetValue(tableName, out var table))
            throw new InvalidOperationException(NoSuchWritableTable(tableName));

        if (returningColumns is not null)
        {
            ThrowIfUnknownReturningColumn(returningColumns, table);
        }

        var (setList, whereClause) = SplitUpdateSetAndWhere(updateTarget.Tail);

        // SQLite: `cannot UPDATE generated column "total"` — before any route below writes (SqlParser.GeneratedColumns).
        GeneratedColumnWrites.ThrowIfUpdateSetsGenerated(table, setList, EffectiveDialect);

        // `SET col = DEFAULT` takes what an INSERT leaving the column out would store; a generated key is drawn once per
        // row and shared by the foreign-key check below and the write (SqlSetDefault).
        var setDefaults = setList.Contains("DEFAULT", StringComparison.OrdinalIgnoreCase) ? new SqlSetDefault(table) : null;

        // Foreign-key actions before the update writes (issue #789, item D1): a changed referenced key cascades / nulls
        // the child references or is rejected, and a changed foreign-key column must reference an existing parent row.
        SqlForeignKeyEnforcement.BeforeUpdate(tables, tableName, table, whereClause, setList, setDefaults);

        // A subquery in the WHERE or a SET value is answered by the AST evaluator (SqlParser.DML.Subqueries).
        if (ContainsSubquery(setList) || ContainsSubquery(whereClause))
        {
            ExecuteUpdateThroughAst(
                updateTarget.NormalizedSql, tableName, table, wal, withExecutor, returningColumns, setDefaults,
                updateTarget.RowLimit);
            return;
        }

        // A hexadecimal literal in the WHERE (id = 0x1) is read in decimal, as SQLite reads it: the table's evaluators
        // take a value as text and matched nothing. A SET value is read by its column's type (ParseValue).
        whereClause = SqlScalarExpression.ReplaceHexIntegerLiterals(whereClause);

        // A double-quoted name that is not a column is SQLite's string literal (SqlParser.DoubleQuotedNames).
        whereClause = QuoteWhereStringLiterals(whereClause, tableName, table);
        SqlPredicateSyntax.ThrowIfIncomplete(whereClause);   // issue #977: a predicate cut off mid-way is "incomplete input"
        ThrowIfRowIdUpdateConflicts(tableName, table, setList, whereClause);

        // Bracket-aware split: `SET embedding = [0.5, 0.25]` is one assignment, not two
        // (SqlInPredicate.SplitTopLevelComma honours quotes, parentheses and bracketed literals).
        // A double-quoted name in a SET value that is not a column is SQLite's string literal
        // (SqlParser.DoubleQuotedNames): `SET s = upper("q")` stored the text upper("q").
        var setClauses = SqlInPredicate.SplitTopLevelComma(setList)
            .Select(clause => clause.IndexOf('=') is var eq and > 0
                ? string.Concat(clause.AsSpan(0, eq + 1), QuoteWhereStringLiterals(clause[(eq + 1)..], tableName, table))
                : clause)
            .ToList();

        // SQLite's "no such column" in a SET value or the WHERE (SqlParser.ColumnScope): `SET s = upper(xs)` stored the
        // text "upper(xs)", and `WHERE xs = 1` updated nothing.
        // A bare word (`SET status = active`) keeps its lenient literal reading, option 2 of issue #525.
        ThrowIfDmlNamesUnknownColumn(
            table,
            tableName,
            setClauses.Where(static c => c.IndexOf('=') > 0)
                .Select(static c => c[(c.IndexOf('=') + 1)..].Trim())
                .Where(static v => !AstExecutor.IsPlainName(v)),
            whereClause);

        var updates = new Dictionary<string, object?>();
        List<KeyValuePair<string, Func<Dictionary<string, object>, object?>>>? computed = null;
        foreach (var setClause in setClauses)
        {
            // Split at the FIRST '=' only. A bound text value may contain '=' itself (a URL query string, a
            // source line), and Split('=') produced three parts for those and silently dropped the assignment —
            // the same class as known issue 7: the value was not the value.
            int assign = setClause.IndexOf('=');
            if (assign > 0)
            {
                // The column may be quoted ([body], "body", `body`): SQLite accepts all three, and a client that
                // quotes identifiers (linq2db's SQLite dialect, EF Core) would otherwise have every assignment
                // dropped — `table.Columns.IndexOf("[body]")` is -1, the SET list became empty and the UPDATE
                // matched nothing while reporting success.
                var colName = SqlIdentifierScanner.IdentifierText(setClause[..assign].Trim());
                var valueStr = setClause[(assign + 1)..].Trim();

                // Find column type
                var colIndex = table.Columns.IndexOf(colName);
                if (colIndex >= 0)
                {
                    var colType = table.ColumnTypes[colIndex];

                    if (setDefaults is not null && SqlSetDefault.IsDefaultKeyword(valueStr) && SqlSetDefault.Applies(table, colIndex))
                    {
                        (computed ??= []).Add(new(colName, setDefaults.For(colIndex)));
                        continue;
                    }

                    // Issue #525 (option 2), exception: an unquoted date in a date/time column stays a date. A DATETIME
                    // column cannot hold the integer 2008 that SQLite's `2024-01-15` arithmetic would store.
                    if (colType == DataType.DateTime && !IsPlainSetLiteral(valueStr) && TryParseDateTimeLiteral(valueStr, out var temporal))
                    {
                        updates[colName] = temporal;
                        continue;
                    }

                    // `SET n = n + 1`, `SET name = upper(name)`, and — under option 2 of issue #525 — a constant
                    // expression such as `SET label = 2 * 3`: computed per row (see SqlParser.SetExpressions).
                    if (IsComputedSetValue(valueStr, table.Columns, out var expression))
                    {
                        (computed ??= []).Add(new(colName, CompileSetExpression(expression, colType)));
                        continue;
                    }

                    updates[colName] = ParseSetLiteral(valueStr, colType);
                }
                else
                {
                    // SQLite reports "no such column" here; dropping the assignment silently changed nothing and
                    // said nothing, which is the same failure mode as the literal-escaping defect (known issue 7).
                    throw new InvalidOperationException(
                        $"Column '{colName}' does not exist in table '{tableName}' (UPDATE SET list).");
                }
            }
        }

        // Issue #1162: UPDATE triggers fire BEFORE and AFTER the statement with the OLD and NEW row images. The
        // trigger-aware path materializes the matching rows first; tables without UPDATE triggers keep the zero-cost
        // single-pass path below.
        List<(Dictionary<string, object> OldRow, Dictionary<string, object> NewRow)>? triggerRows = null;
        if (ShouldFireTriggers(tableName, TriggerEvent.Update))
        {
            var oldRows = table.Select(whereClause, orderBy: null, asc: true, noEncrypt: false);
            if (updateTarget.RowLimit is { } triggerLimit && oldRows.Count > triggerLimit)
            {
                oldRows = oldRows.GetRange(0, Math.Max(0, triggerLimit));
            }

            triggerRows = new List<(Dictionary<string, object>, Dictionary<string, object>)>(oldRows.Count);
            foreach (var oldRow in oldRows)
            {
                var newRow = BuildTriggerUpdatedRow(oldRow, updates, computed);
                triggerRows.Add((oldRow, newRow));
                FireTriggers(tableName, TriggerTiming.Before, TriggerEvent.Update, newRow: newRow, oldRow: oldRow);
            }
        }

        // Issue #8: single-pass — UpdateAffectedCount applies the update AND returns the affected
        // count, so change-tracking no longer needs a separate full Select pass (the old code
        // materialized every matching row just to count them).
        var affectedCount = computed is null
            ? (updateTarget.RowLimit is { } updateLimit
                ? table.UpdateAffectedCount(whereClause, updates, updateLimit)
                : table.UpdateAffectedCount(whereClause, updates))
            : (updateTarget.RowLimit is null
                ? table.UpdateAffectedCount(whereClause, updates!, computed)
                : throw new NotSupportedException(
                    "UPDATE TOP (n) with a value computed from the row (SET col = expression) is not supported: " +
                    "only constant SET values can be limited by TOP."));

        if (triggerRows is not null)
        {
            foreach (var (oldRow, newRow) in triggerRows)
            {
                FireTriggers(tableName, TriggerTiming.After, TriggerEvent.Update, newRow: newRow, oldRow: oldRow);
            }
        }

        LastChanges = affectedCount;
        _totalChanges += affectedCount;

        // RETURNING: query updated rows after update
        if (returningColumns is not null)
        {
            var updatedRows = returningColumns.Exists(MentionsHiddenColumn)
                ? SelectWithHiddenColumns(table, whereClause, orderBy: null, asc: true, noEncrypt: false)
                : table.Select(whereClause, orderBy: null, asc: true, noEncrypt: false);
            _pendingQueryResults = ProjectReturningRows(updatedRows, returningColumns);
        }

        wal?.Log(sqlWithoutReturning);
    }

    /// <summary>
    /// Splits the text after <c>SET</c> into the SET list and the WHERE clause (empty when there is none), at the first
    /// WHERE keyword outside a quoted literal, a quoted identifier or parentheses.
    /// </summary>
    private static (string SetList, string Where) SplitUpdateSetAndWhere(string text)
    {
        int depth = 0;
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c is '\'' or '"' or '`' or '[')
            {
                char close = c == '[' ? ']' : c;
                i++;
                while (i < text.Length)
                {
                    if (text[i] != close)
                    {
                        i++;
                        continue;
                    }

                    if (close != ']' && i + 1 < text.Length && text[i + 1] == close)
                    {
                        i += 2; // a doubled quote is one quote of data
                        continue;
                    }

                    i++;
                    break;
                }

                continue;
            }

            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth--;
            }
            else if (depth == 0 && (c is 'W' or 'w') && i > 0 && char.IsWhiteSpace(text[i - 1]) &&
                     string.Compare(text, i, WhereKeyword, 0, 5, StringComparison.OrdinalIgnoreCase) == 0 &&
                     (i + 5 == text.Length || char.IsWhiteSpace(text[i + 5]) || text[i + 5] == '('))
            {
                return (text[..i].Trim(), text[(i + 5)..].Trim());
            }

            i++;
        }

        return (text.Trim(), string.Empty);
    }

    /// <summary>
    /// Executes DELETE statement with RETURNING clause and change tracking support.
    /// </summary>
    private void ExecuteDelete(string sql, IWAL? wal, AstExecutor? withExecutor = null)
    {
        if (isReadOnly)
            throw new ReadOnlyDatabaseException("Cannot delete in readonly mode");

        LastChanges = 0;
        var returningColumns = TryExtractReturningColumns(sql, out var sqlWithoutReturning);

        // Parse DELETE SQL: DELETE FROM table [[AS] alias] [WHERE condition]
        var deleteTarget = SqlDmlTarget.ParseDelete(sqlWithoutReturning, allowRowLimit: IsTSqlProfile);

        var tableName = SqlIdentifierScanner.IdentifierText(deleteTarget.TableToken.AsSpan()).Trim('\'');
        if (!tables.TryGetValue(tableName, out var table))
            throw new InvalidOperationException(NoSuchWritableTable(tableName));

        if (returningColumns is not null)
        {
            ThrowIfUnknownReturningColumn(returningColumns, table);
        }

        // A hexadecimal literal in the WHERE (id = 0x2) is read in decimal, as SQLite reads it: the table's evaluators
        // take a value as text and matched nothing.
        var whereClause = SqlScalarExpression.ReplaceHexIntegerLiterals(deleteTarget.Tail);

        // A double-quoted name that is not a column is SQLite's string literal (SqlParser.DoubleQuotedNames).
        whereClause = QuoteWhereStringLiterals(whereClause, tableName, table);
        SqlPredicateSyntax.ThrowIfIncomplete(whereClause);   // issue #977: a predicate cut off mid-way is "incomplete input"

        // Issue #8: single-pass delete — DeleteAffectedRows deletes AND returns the affected rows,
        // so RETURNING + affected-count no longer need a separate full Select pass (the old code
        // materialized matching rows twice: once here and once inside Table.Delete).
        // A subquery in the WHERE is answered by the AST evaluator (SqlParser.DML.Subqueries).
        if (!ContainsSubquery(whereClause))
        {
            // SQLite's "no such column" (SqlParser.ColumnScope): `DELETE FROM t WHERE xs = 1` deleted nothing.
            ThrowIfDmlNamesUnknownColumn(table, tableName, [], whereClause);
        }

        // Foreign-key actions for the rows this statement deletes (issue #789, item D1): RESTRICT/NO ACTION reject,
        // CASCADE deletes the child rows, SET NULL clears their reference.
        SqlForeignKeyEnforcement.BeforeDelete(tables, tableName, table, whereClause);

        // Issue #1162: DELETE triggers fire BEFORE and AFTER the rows are removed with the OLD row image. The
        // subquery path fires its own triggers around the AST delete; tables without DELETE triggers keep the
        // zero-cost path.
        var triggerOldRows = CaptureDeleteTriggerRows(table, tableName, whereClause, deleteTarget.RowLimit);

        var affectedRows = ContainsSubquery(whereClause)
            ? DeleteThroughAst(deleteTarget.NormalizedSql, tableName, table, withExecutor, deleteTarget.RowLimit)
            : table.DeleteAffectedRows(whereClause, deleteTarget.RowLimit);

        FireAfterDeleteTriggers(tableName, triggerOldRows);
        var affectedCount = affectedRows.Count;

        if (returningColumns is not null)
        {
            _pendingQueryResults = ProjectReturningRows(affectedRows, returningColumns);
        }

        LastChanges = affectedCount;
        _totalChanges += affectedCount;

        wal?.Log(sqlWithoutReturning);
    }

    /// <summary>
    /// Captures the rows a DELETE is about to remove and fires their BEFORE DELETE triggers when the table has a
    /// DELETE trigger and the statement uses the text path (the subquery path fires its own; issue #1162).
    /// </summary>
    private List<Dictionary<string, object>>? CaptureDeleteTriggerRows(
        ITable table, string tableName, string whereClause, int? rowLimit)
    {
        if (ContainsSubquery(whereClause) || !ShouldFireTriggers(tableName, TriggerEvent.Delete))
        {
            return null;
        }

        var rows = table.Select(whereClause, orderBy: null, asc: true, noEncrypt: false);
        if (rowLimit is { } limit && rows.Count > limit)
        {
            rows = rows.GetRange(0, Math.Max(0, limit));
        }

        foreach (var oldRow in rows)
        {
            FireTriggers(tableName, TriggerTiming.Before, TriggerEvent.Delete, oldRow: oldRow);
        }

        return rows;
    }

    /// <summary>Fires the AFTER DELETE triggers for the rows captured before the delete (issue #1162).</summary>
    private void FireAfterDeleteTriggers(string tableName, List<Dictionary<string, object>>? oldRows)
    {
        if (oldRows is null)
        {
            return;
        }

        foreach (var oldRow in oldRows)
        {
            FireTriggers(tableName, TriggerTiming.After, TriggerEvent.Delete, oldRow: oldRow);
        }
    }

    /// <summary>
    /// The pattern for <c>FUNCTION(column)</c> whose group 1 is the bare column name. The column may be quoted in
    /// brackets, backticks or double quotes and qualified by a table or alias, as linq2db writes it
    /// (<c>Sum([t1].[amount])</c>); only a bare name was read before, so <c>SUM([amount])</c> or <c>SUM(x.amount)</c>
    /// produced no value at all.
    /// </summary>
    /// <param name="function">The aggregate function name.</param>
    /// <returns>The case-insensitive pattern.</returns>
    private static string AggregateArgumentPattern(string function)
        => function + @"\(\s*(?:[\[`""]?\w+[\]`""]?\s*\.\s*)?[\[`""]?([a-zA-Z_]\w*)[\]`""]?\s*\)";

    /// <summary>
    /// Whether the select list calls MIN or MAX with one argument, the aggregate. With two or more they are SQLite's
    /// scalar functions, the least and greatest of their arguments per row: routed as aggregates, <c>SELECT min(id, 5)
    /// FROM t</c> returned no row.
    /// </summary>
    /// <param name="selectClause">The text between SELECT and FROM.</param>
    private static bool HasMinMaxAggregate(string selectClause)
    {
        foreach (var name in (ReadOnlySpan<string>)["MIN(", "MAX("])
        {
            int at = 0;
            while ((at = selectClause.IndexOf(name, at, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                int open = at + name.Length - 1;
                bool isCall = at == 0 || !(char.IsLetterOrDigit(selectClause[at - 1]) || selectClause[at - 1] is '_' or '.');
                int close = FindClosingParenthesis(selectClause, open);
                if (isCall && (close < 0 || SqlInPredicate.SplitTopLevelComma(selectClause[(open + 1)..close]).Count <= 1))
                {
                    return true;
                }

                at = open + 1;
            }
        }

        return false;
    }

    /// <summary>
    /// Executes aggregate query (COUNT, SUM, AVG, MAX, MIN).
    /// </summary>
    private List<Dictionary<string, object>> ExecuteAggregateQuery(string selectClause, string[] parts)
    {

        // A statement whose select list *is* COUNT(*) was answered by the fast path before this one; reaching here
        // means COUNT(*) is one item among others (SELECT grp, COUNT(*) AS n … GROUP BY grp), so the projection and
        // the grouping below must run instead of collapsing the whole statement into a bare count.

        // The table and the grouping column are read without their quotes or table qualifier: linq2db writes
        // `FROM [notes] [g_1] ... GROUP BY [g_1].[body]`, and the rows are keyed by the bare column name, so `[notes]`
        // matched no table (no rows) and `x.body` matched no column (every row in one group).
        var fromIdx = IndexOfKeyword(parts, SqlConstants.FROM);
        var tableName = fromIdx > 0 && fromIdx + 1 < parts.Length ? parts[fromIdx + 1].Trim('`', '"', '[', ']') : null;

        if (tableName is null || !tables.ContainsKey(tableName))
            return [];

        var having = ReadHavingClause(parts);

        // The rows the WHERE clause selects: from WHERE to the first GROUP, HAVING, ORDER or LIMIT after it. Up to now every
        // row was fetched, so `SELECT SUM(amount) FROM t WHERE id > 2` or `... WHERE id > 1 GROUP BY grp` aggregated the
        // whole table.
        var whereIdx = IndexOfKeyword(parts, SqlConstants.WHERE);
        string? whereClause = null;
        if (whereIdx > 0)
        {
            whereClause = string.Join(" ", parts, whereIdx + 1, ClauseEnd(parts, whereIdx, GroupKeyword, HavingKeyword, SqlConstants.ORDER, SqlConstants.LIMIT) - whereIdx - 1);
        }

        var table = tables[tableName];
        var where = string.IsNullOrWhiteSpace(whereClause) ? null : whereClause;
        SqlPredicateSyntax.ThrowIfIncomplete(where);   // issue #977: a predicate cut off mid-way is "incomplete input"
        // A hidden column the statement names outside this select list (`WHERE rowid = (SELECT max(rowid) …)`) is read too.
        var allRows = _readsHiddenColumns
            ? SelectWithHiddenColumns(table, where, orderBy: null, asc: true, noEncrypt: false)
            : SelectIncludingHiddenIfRequested(table, where, selectClause, noEncrypt: false);

        // The select list, item by item. It used to be searched for one call of each of COUNT, SUM, AVG, MAX and MIN, each
        // written to a fixed key: SELECT MIN(aid), MAX(aid) answered (3, 1), a second SUM was dropped, an alias was ignored,
        // and every value went through Convert.ToDecimal, so MIN(name) over text failed with a FormatException.
        // SELECT DISTINCT over groups: the word was read as part of the first item, which then failed to parse.
        var distinct = StartsWithDistinct(selectClause.Trim());
        if (distinct)
        {
            selectClause = selectClause.Trim()[8..].TrimStart();
        }

        // `*` is each of the table's columns, read from the group's first row: SELECT * … GROUP BY returned every row.
        var items = SqlInPredicate.SplitTopLevelComma(selectClause)
            .SelectMany(item => item.Trim() == "*"
                ? table.Columns.Where(static c => !Constants.PersistenceConstants.IsHiddenInternalColumnName(c))
                : [item.Trim()])
            .Select(item => AggregateSelectItem.Parse(item, ColumnCollationReader(table)))
            .ToList();
        // An unaliased COUNT(*) is named by its source text as SQLite names it; an aliased one takes its alias.
        AggregateSelectItem.AssignOutputNames(items);

        // GROUP BY: a list of expressions, positions or select-list aliases. It used to read the single token after BY, so
        // GROUP BY id % 2 grouped by id, and a NULL key became the text "NULL".
        var groupIdx = IndexOfKeyword(parts, GroupKeyword);
        List<(Func<Dictionary<string, object>, object?> Value, CollationType Collation)>? groupKeys = null;
        if (groupIdx > 0 && groupIdx + 1 < parts.Length && parts[groupIdx + 1].Equals(SqlConstants.BY, StringComparison.OrdinalIgnoreCase))
        {
            var groupText = string.Join(" ", parts, groupIdx + 2, ClauseEnd(parts, groupIdx, HavingKeyword, SqlConstants.ORDER, SqlConstants.LIMIT) - groupIdx - 2);
            groupKeys = [.. SqlInPredicate.SplitTopLevelComma(groupText).Select(term => GroupKey(term.Trim(), items, table))];
        }

        var groups = new List<List<Dictionary<string, object>>>();
        if (groupKeys is null)
        {
            // Without GROUP BY the whole table is one group, so an aggregate over no rows still answers one row.
            groups.Add(allRows);
        }
        else
        {
            var byKey = new Dictionary<string, List<Dictionary<string, object>>>(StringComparer.Ordinal);
            foreach (var row in allRows)
            {
                var key = string.Join('\u0001', groupKeys.Select(k => k.Value(row) is { } v and not DBNull ? AggregateValues.GroupKey(v, k.Collation) : "\u0000"));
                if (!byKey.TryGetValue(key, out var groupRows))
                {
                    byKey[key] = groupRows = [];
                    groups.Add(groupRows);
                }

                groupRows.Add(row);
            }

            // SQLite groups by sorting on the GROUP BY key, so without an ORDER BY the groups come out in key order
            // (with each key's collation); they came out in the order their first rows were met.
            groups.Sort((left, right) => CompareGroupKeys(groupKeys, left[0], right[0]));
        }

        var grouped = new List<(Dictionary<string, object> Result, List<Dictionary<string, object>> Rows)>(groups.Count);
        foreach (var groupRows in groups)
        {
            var result = new Dictionary<string, object>();
            foreach (var item in items)
            {
                ProjectionKeyNameNormalizer.AddColumn(result, item.OutputName, item.Evaluate(groupRows));
            }

            if (having is not null && !HavingMatches(table, having, groupRows, result))
                continue;

            grouped.Add((result, groupRows));
        }

        // ORDER BY and LIMIT were not applied to an aggregate query at all.
        var orderIdx = IndexOfKeyword(parts, SqlConstants.ORDER);
        if (orderIdx > 0 && orderIdx + 1 < parts.Length && parts[orderIdx + 1].Equals(SqlConstants.BY, StringComparison.OrdinalIgnoreCase))
        {
            var orderText = string.Join(" ", parts, orderIdx + 2, ClauseEnd(parts, orderIdx, SqlConstants.LIMIT) - orderIdx - 2);
            IOrderedEnumerable<(Dictionary<string, object> Result, List<Dictionary<string, object>> Rows)>? ordered = null;
            foreach (var term in SqlInPredicate.SplitTopLevelComma(orderText))
            {
                var (key, descending, collation, nullsFirst) = AggregateOrderKey(term.Trim(), items, ColumnCollationReader(table));
                // OrderByDescending inverts the comparer, so the comparer's NULL placement is the opposite of the
                // direction's own: SQLite keeps NULLS FIRST/LAST independent of ASC/DESC.
                var comparer = AggregateValues.OrderComparer(collation, descending ? !nullsFirst : nullsFirst);
                if (ordered is null)
                {
                    ordered = descending
                        ? grouped.OrderByDescending(key, comparer)
                        : grouped.OrderBy(key, comparer);
                }
                else
                {
                    ordered = descending
                        ? ordered.ThenByDescending(key, comparer)
                        : ordered.ThenBy(key, comparer);
                }
            }

            if (ordered is not null)
                grouped = [.. ordered];
        }

        IEnumerable<Dictionary<string, object>> results = grouped.Select(static g => g.Result);
        if (distinct)
        {
            results = RemoveDuplicateRows([.. results], ColumnCollationReader(table));
        }

        var limitIdx = IndexOfKeyword(parts, SqlConstants.LIMIT);
        if (limitIdx > 0)
        {
            var (limit, offset) = ParseLimitClause(parts, limitIdx);
            if (offset is > 0)
                results = results.Skip(offset.Value);
            if (limit.HasValue)
                results = results.Take(limit.Value);
        }

        return [.. results];
    }

    /// <summary>The index of the first of <paramref name="keywords"/> after <paramref name="start"/>, or the length.</summary>
    private static int ClauseEnd(string[] parts, int start, params string[] keywords)
    {
        for (var i = start + 1; i < parts.Length; i++)
        {
            if (keywords.Any(keyword => parts[i].Equals(keyword, StringComparison.OrdinalIgnoreCase)))
                return i;
        }

        return parts.Length;
    }

    /// <summary>
    /// A GROUP BY term: a select-list position (GROUP BY 1), a select-list alias, or an expression. A name that is both a
    /// column of the table and a select-list alias is the column, as SQLite reads it: <c>SELECT UPPER(b) AS b … GROUP BY b</c>
    /// groups by the column b, not by UPPER(b). The key compares with the term's collation (SQLite's rule: an explicit
    /// COLLATE, else a column's declared one), so a NOCASE column groups 'b' and 'B' together.
    /// </summary>
    private static (Func<Dictionary<string, object>, object?> Value, CollationType Collation) GroupKey(
        string term, List<AggregateSelectItem> items, ITable table)
    {
        if (int.TryParse(term, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var position) &&
            position >= 1 && position <= items.Count && items[position - 1].Aggregate is null)
        {
            return (items[position - 1].ValueOf!, items[position - 1].Collation);
        }

        var name = term.Trim('`', '"', '[', ']');
        var aliased = table.Columns.Contains(name, StringComparer.OrdinalIgnoreCase)
            ? null
            : items.Find(i => i.Aggregate is null && i.Alias is not null && i.Alias.Equals(name, StringComparison.OrdinalIgnoreCase));
        return aliased is not null
            ? (aliased.ValueOf!, aliased.Collation)
            : (AggregateSelectItem.ValueReader(term) ?? throw new InvalidOperationException($"GROUP BY term is not supported: {term}"),
               AggregateSelectItem.CollationOf(term, ColumnCollationReader(table)));
    }

    /// <summary>Compares two groups by their GROUP BY keys, read from one row of each, in SQLite's order.</summary>
    private static int CompareGroupKeys(
        List<(Func<Dictionary<string, object>, object?> Value, CollationType Collation)> keys,
        Dictionary<string, object> left,
        Dictionary<string, object> right)
    {
        foreach (var (value, collation) in keys)
        {
            int comparison = AggregateValues.Compare(value(left), value(right), collation);
            if (comparison != 0)
            {
                return comparison;
            }
        }

        return 0;
    }

    /// <summary>The declared collation of a column of <paramref name="table"/>, by name (BINARY for an unknown name).</summary>
    private static Func<string, CollationType> ColumnCollationReader(ITable table) => name =>
    {
        int index = table.Columns.FindIndex(column => column.Equals(name, StringComparison.OrdinalIgnoreCase));
        return index >= 0 && index < table.ColumnCollations.Count ? table.ColumnCollations[index] : CollationType.Binary;
    };

    /// <summary>
    /// An ORDER BY key of an aggregate query: a position (ORDER BY 2), an aggregate call (ORDER BY COUNT(*)), an output
    /// name or alias, or an expression over the group's first row and its output — with SQLite's key suffixes
    /// <c>COLLATE name</c>, <c>ASC|DESC</c> and <c>NULLS FIRST|LAST</c>. The NULLS clause used to reach the value
    /// reader as part of the expression, so <c>GROUP BY a ORDER BY a NULLS LAST</c> failed as an unsupported term.
    /// </summary>
    private static (
        Func<(Dictionary<string, object> Result, List<Dictionary<string, object>> Rows), object?> Key,
        bool Descending,
        CollationType Collation,
        bool NullsFirst) AggregateOrderKey(
        string term,
        List<AggregateSelectItem> items,
        Func<string, CollationType> columnCollation)
    {
        var tokens = SqlLiteralScanner.SplitTopLevelWhitespace(term);
        int end = tokens.Count;
        bool? nullsFirst = null;
        bool descending = false;

        if (end >= 2 && tokens[end - 2].Equals("NULLS", StringComparison.OrdinalIgnoreCase) &&
            (tokens[end - 1].Equals("FIRST", StringComparison.OrdinalIgnoreCase) ||
             tokens[end - 1].Equals("LAST", StringComparison.OrdinalIgnoreCase)))
        {
            nullsFirst = tokens[end - 1].Equals("FIRST", StringComparison.OrdinalIgnoreCase);
            end -= 2;
        }

        if (end >= 1 &&
            (tokens[end - 1].Equals("ASC", StringComparison.OrdinalIgnoreCase) ||
             tokens[end - 1].Equals("DESC", StringComparison.OrdinalIgnoreCase)))
        {
            descending = tokens[end - 1].Equals("DESC", StringComparison.OrdinalIgnoreCase);
            end--;
        }

        int keyEnd = end;
        if (keyEnd >= 2 && tokens[keyEnd - 2].Equals("COLLATE", StringComparison.OrdinalIgnoreCase))
        {
            keyEnd -= 2;
        }

        if (keyEnd == 0)
        {
            throw new InvalidOperationException($"ORDER BY term is not supported: {term}");
        }

        // SQLite: NULL is the smallest value, so it leads an ascending sort and trails a descending one.
        bool effectiveNullsFirst = nullsFirst ?? !descending;
        var collation = AggregateSelectItem.CollationOf(string.Join(" ", tokens.Take(end)), columnCollation);
        var key = ResolveAggregateOrderKey(string.Join(" ", tokens.Take(keyEnd)), items);
        return (key, descending, collation, effectiveNullsFirst);
    }

    /// <summary>The value reader of an aggregate query's ORDER BY key after its <c>COLLATE</c>/<c>ASC|DESC</c>/<c>NULLS</c> suffixes are stripped.</summary>
    private static Func<(Dictionary<string, object> Result, List<Dictionary<string, object>> Rows), object?> ResolveAggregateOrderKey(
        string term,
        List<AggregateSelectItem> items)
    {
        if (int.TryParse(term, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var position) &&
            position >= 1 && position <= items.Count)
        {
            var name = items[position - 1].OutputName;
            return g => g.Result[name];
        }

        var output = items.Find(i => i.OutputName.Equals(term.Trim('`', '"', '[', ']'), StringComparison.OrdinalIgnoreCase));
        if (output is not null)
        {
            return g => g.Result[output.OutputName];
        }

        if (AggregateSelectItem.TryParseAggregate(term) is { } call)
        {
            return g => call.Evaluate(g.Rows);
        }

        var reader = AggregateSelectItem.ValueReader(term) ?? throw new InvalidOperationException($"ORDER BY term is not supported: {term}");
        return g =>
        {
            var lookup = g.Rows.Count > 0
                ? new Dictionary<string, object>(g.Rows[0], StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in g.Result)
            {
                lookup[key] = value;
            }

            return reader(lookup);
        };
    }

    /// <summary>An aggregate call inside a HAVING clause: the function, and <c>*</c> or the bare column name.</summary>
    private static readonly System.Text.RegularExpressions.Regex HavingAggregateRegex = new(
        @"\b(COUNT|SUM|AVG|MAX|MIN)\s*\(\s*(?:(\*)|(?:[\[`""]?\w+[\]`""]?\s*\.\s*)?[\[`""]?([a-zA-Z_]\w*)[\]`""]?)\s*\)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// The HAVING clause of an aggregate query: the tokens after HAVING up to ORDER or LIMIT, or <c>null</c> when there
    /// is none.
    /// </summary>
    private static readonly Regex CaseKeywordPattern = new(
        @"(?:^|[^\w.$'""`\[])CASE(?:$|[^\w$])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// Whether a SELECT over one table groups (GROUP BY or HAVING) with no aggregate in its select list, so the aggregate
    /// path must answer it: it went to the plain scan, which ignored both, so <c>SELECT aid FROM b GROUP BY aid</c> came
    /// back with every row and <c>HAVING MAX(v) = 'q'</c> filtered nothing. A derived table and <c>alias.*</c> keep
    /// their paths.
    /// </summary>
    private static bool GroupsWithoutAggregateItems(string[] parts, int fromIdx, string selectCode) =>
        (IndexOfKeyword(parts, GroupKeyword) > fromIdx || IndexOfKeyword(parts, HavingKeyword) > fromIdx) &&
        fromIdx + 1 < parts.Length && !parts[fromIdx + 1].StartsWith('(') &&
        !SqlInPredicate.SplitTopLevelComma(selectCode).Exists(static item => item.Trim().EndsWith(".*", StringComparison.Ordinal));

    private static string? ReadHavingClause(string[] parts)
    {
        var havingIdx = IndexOfKeyword(parts, HavingKeyword);
        if (havingIdx < 0)
            return null;

        var end = parts.Length;
        for (var i = havingIdx + 1; i < parts.Length; i++)
        {
            if (parts[i].Equals(SqlConstants.ORDER, StringComparison.OrdinalIgnoreCase)
                || parts[i].Equals(SqlConstants.LIMIT, StringComparison.OrdinalIgnoreCase))
            {
                end = i;
                break;
            }
        }

        var clause = string.Join(" ", parts, havingIdx + 1, end - havingIdx - 1);
        return string.IsNullOrWhiteSpace(clause) ? null : clause;
    }

    /// <summary>
    /// Whether a group meets the HAVING clause. Each aggregate call in the clause is computed over the group's rows and
    /// replaced by a placeholder column, and the condition is then evaluated by the table's own WHERE evaluator
    /// (<see cref="ITable.MatchesPredicate"/>) against the group's result row, so a clause may also compare the grouping
    /// column (<c>HAVING COUNT(*) > 1 AND body &lt;&gt; 'x'</c>) and a clause it cannot evaluate is refused as in WHERE.
    /// Up to now HAVING was not applied, and every group was returned.
    /// </summary>
    private static bool HavingMatches(ITable table, string having, List<Dictionary<string, object>> groupRows, Dictionary<string, object> result)
    {
        var row = new Dictionary<string, object>(result, StringComparer.OrdinalIgnoreCase);
        if (groupRows.Count > 0)
        {
            foreach (var (key, value) in groupRows[0])
                row.TryAdd(key, value);
        }

        var index = 0;
        var condition = HavingAggregateRegex.Replace(having, match =>
        {
            var placeholder = $"having_aggregate_{index++}";
            row[placeholder] = HavingAggregate(
                match.Groups[1].Value,
                match.Groups[2].Success ? null : match.Groups[3].Value,
                groupRows) ?? DBNull.Value;
            return placeholder;
        });

        return table.MatchesPredicate(row, condition);
    }

    /// <summary>One aggregate over a group's rows, as the select list computes it: NULLs are skipped, SUM, AVG, MAX and MIN
    /// of no values are NULL, and MAX and MIN keep the value they pick. Every value was converted to a number, so
    /// <c>HAVING MAX(v) > 'p'</c> over text failed with a FormatException.</summary>
    private static object? HavingAggregate(string function, string? column, List<Dictionary<string, object>> rows) =>
        AggregateValues.Compute(
            function.ToUpperInvariant(),
            column is null ? null : r => r.TryGetValue(column, out var v) ? v : null,
            distinct: false,
            rows);

    /// <summary>
    /// Tracks column usage for statistics and optimization.
    /// </summary>
    private void TrackColumnUsage(string tableName, string? whereClause)
    {
        // Stub implementation for column tracking
        // This method can be extended in the future for query optimization and statistics gathering
    }

    /// <summary>
    /// Attempts to execute a query using vector index optimization if available.
    /// </summary>
    private static List<Dictionary<string, object>>? TryExecuteVectorOptimized(string sql, string selectClause, string tableName, string? orderBy, int limit, bool noEncrypt)
    {
        // Return null if no vector optimization available; caller will use standard execution
        return null;
    }
}

internal static class ProjectionKeyNameNormalizer
{
    internal static IReadOnlyDictionary<string, int> BuildDuplicateCounts(IEnumerable<string> names)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var name in names)
        {
            var normalized = NormalizeIdentifier(name);
            if (normalized.Length == 0)
            {
                continue;
            }

            counts[normalized] = counts.TryGetValue(normalized, out var existing)
                ? existing + 1
                : 1;
        }

        return counts;
    }

    internal static void ThrowIfExplicitAliasCollisions(IEnumerable<string?> explicitAliases)
    {
        var collisions = explicitAliases
            .Where(alias => !string.IsNullOrWhiteSpace(alias))
            .Select(NormalizeIdentifier)
            .Where(normalized => normalized.Length > 0)
            .GroupBy(normalized => normalized, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToArray();

        if (collisions.Length > 0)
        {
            throw new InvalidOperationException(
                $"Duplicate explicit column alias(es) detected: {string.Join(", ", collisions)}. " +
                "Each projected column alias must be unique.");
        }
    }

    internal static string ResolveOutputName(
        string baseName,
        string? qualifier,
        string? explicitAlias,
        IReadOnlyDictionary<string, int> duplicateCounts)
    {
        if (!string.IsNullOrWhiteSpace(explicitAlias))
        {
            return NormalizeIdentifier(explicitAlias);
        }

        var normalizedBaseName = NormalizeIdentifier(baseName);
        var normalizedQualifier = NormalizeIdentifier(qualifier);

        if (duplicateCounts.TryGetValue(normalizedBaseName, out var count)
            && count > 1
            && normalizedQualifier.Length > 0)
        {
            return $"{normalizedQualifier}.{normalizedBaseName}";
        }

        return normalizedBaseName;
    }

    /// <summary>
    /// Adds a projected column to an output row under <paramref name="name"/>, or, when an earlier column of the row
    /// already holds that name, under <c>name:1</c>, <c>name:2</c> and so on: the names SQLite gives repeated columns of
    /// a view or subquery. A row is keyed by name, so the second <c>id</c> of <c>SELECT id, id</c> overwrote the first
    /// and the result lost a column; the columns stay in order, so a reader by ordinal reads each one.
    /// </summary>
    /// <param name="row">The output row being built, columns in SELECT-list order.</param>
    /// <param name="name">The column's output name.</param>
    /// <param name="value">The column's value.</param>
    internal static void AddColumn(Dictionary<string, object> row, string name, object value)
    {
        if (row.TryAdd(name, value))
        {
            return;
        }

        int suffix = 1;
        while (!row.TryAdd(string.Create(CultureInfo.InvariantCulture, $"{name}:{suffix}"), value))
        {
            suffix++;
        }
    }

    internal static string NormalizeIdentifier(string? identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            return string.Empty;
        }

        return identifier.Trim().Trim('`', '"', '[', ']');
    }
}

/// <summary>
/// AST Executor - executes SQL AST nodes via the visitor pattern.
/// Provides integration between the parser and the query engine.
/// Supports parameterized queries for EF Core compatibility.
/// </summary>
internal sealed partial class AstExecutor : ISqlVisitor<List<Dictionary<string, object>>>
{
    private readonly Dictionary<string, ITable> _tables;
    private readonly bool _noEncrypt;
    private readonly Dictionary<string, object?> _parameters;
    private readonly Dictionary<string, object?> _normalizedParameters;
    private readonly Dictionary<ExpressionNode, string?> _sharedConditionCache = new(ReferenceEqualityComparer.Instance);

    /// <summary>The group a HAVING condition is being evaluated for, so an aggregate call in it reads that group.</summary>
    private List<Dictionary<string, object>>? _aggregateGroup;

    /// <summary>The GROUP BY of the grouping-set query whose group is being projected, else null.</summary>
    private GroupByNode? _groupingSetQuery;

    /// <summary>The active grouping set of the group being projected (indices into its GROUP BY terms), else null.</summary>
    private List<int>? _activeGroupingSet;

    /// <summary>
    /// The common table expressions in scope, by name: their rows (bare column names) and their columns. A CTE is read
    /// before a table of the same name, as in SQLite.
    /// </summary>
    private readonly Dictionary<string, (List<Dictionary<string, object>> Rows, List<string> Columns)> _commonTables =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The most rows a recursive CTE may produce before it is refused as unbounded.</summary>
    internal const int MaxRecursiveRows = 1_000_000;

    private const string IsNotDistinctFrom = "IS NOT DISTINCT FROM";
    private const string IsDistinctFrom = "IS DISTINCT FROM";
    private const string IsNot = "IS NOT";
    private const string SimilarTo = "SIMILAR TO";
    private const string NotSimilarTo = "NOT SIMILAR TO";
    private const string IsTrueKeyword = "IS TRUE";
    private const string IsNotTrueKeyword = "IS NOT TRUE";
    private const string IsFalseKeyword = "IS FALSE";
    private const string IsNotFalseKeyword = "IS NOT FALSE";
    private const string IsUnknownKeyword = "IS UNKNOWN";
    private const string IsNotUnknownKeyword = "IS NOT UNKNOWN";

    /// <summary>
    /// The declared column collations of the queried table, when the caller names it; otherwise the executor resolves
    /// an unambiguous column name across <c>_tables</c>. Passed to the shared condition compiler (issue #1163).
    /// </summary>
    internal Func<string, CollationType>? ColumnCollation { get; init; }

    private readonly Func<string, CollationType> _defaultColumnCollation;

    private static Func<string, CollationType> BuildDefaultColumnCollation(Dictionary<string, ITable> tables)
    {
        var map = new Dictionary<string, CollationType>(StringComparer.OrdinalIgnoreCase);
        var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Tests and extensions may hand in mocked or custom ITable implementations without schema state (strict
        // Moq mocks throw on an unexpected Columns call); only the engine's concrete tables carry column collations.
        foreach (var table in tables.Values.Where(static table => table is Table or SingleFileTable or SharpCoreDB.Storage.Mvcc.MvccTable))
        {
            CollectTableCollations(table, map, ambiguous);
        }

        return name => !ambiguous.Contains(name) && map.TryGetValue(name, out var collation)
            ? collation
            : CollationType.Binary;
    }

    private static void CollectTableCollations(
        ITable table, Dictionary<string, CollationType> map, HashSet<string> ambiguous)
    {
        for (int i = 0; i < table.Columns.Count; i++)
        {
            var name = table.Columns[i];
            var collation = i < table.ColumnCollations.Count ? table.ColumnCollations[i] : CollationType.Binary;
            if (!map.TryGetValue(name, out var existing))
            {
                map[name] = collation;
            }
            else if (existing != collation)
            {
                ambiguous.Add(name);
            }
        }
    }

    public AstExecutor(Dictionary<string, ITable> tables, bool noEncrypt, Dictionary<string, object?>? parameters = null)
    {
        _tables = tables ?? throw new ArgumentNullException(nameof(tables));
        _noEncrypt = noEncrypt;
        _parameters = parameters ?? new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        _defaultColumnCollation = BuildDefaultColumnCollation(_tables);

        // Parameter keys may be written '@name', ':name' or 'name' — ParameterBinder.Bind strips the marker before it
        // resolves a placeholder, so the AST route does the same (issue #674). Without this a node named `p` never found
        // a dictionary keyed `@p`, which is how a parenthesised OR or an IN list with parameters answered no rows.
        _normalizedParameters = new Dictionary<string, object?>(_parameters.Count, StringComparer.Ordinal);
        foreach (var (key, value) in _parameters)
        {
            _normalizedParameters[key.TrimStart('@', ':')] = value;
        }
    }

    // Backward-compatible constructor used by reflection-based tests.
    public AstExecutor(Dictionary<string, ITable> tables, bool noEncrypt)
        : this(tables, noEncrypt, null)
    {
    }

    /// <summary>
    /// Executes a SELECT node and returns results.
    /// ✅ AUTO-ROWID: Passes column info to ResolveSourceRows for _rowid visibility.
    /// </summary>
    public List<Dictionary<string, object>> ExecuteSelect(SelectNode selectNode)
    {
        return ExecuteSelect(selectNode, outerRow: null);
    }

    /// <summary>
    /// Evaluates a WHERE node against one row with this executor's parameter dictionary — the predicate evaluation a
    /// parameterised <c>SELECT</c> uses, exposed for a parameterised <c>UPDATE</c> whose WHERE names parameters
    /// (issue #674, step 2). A statement without a WHERE matches every row.
    /// </summary>
    /// <param name="where">The WHERE node, or <see langword="null"/>.</param>
    /// <param name="row">The row to test.</param>
    /// <param name="tableAlias">
    /// The table the statement names, when the WHERE writes a qualified column (<c>[TestEntities].[id] = @id</c>, as
    /// linq2db emits): a table row carries bare keys, so the row is evaluated with both forms.
    /// </param>
    /// <returns><see langword="true"/> when the row satisfies the WHERE.</returns>
    internal bool MatchesWhere(WhereNode? where, Dictionary<string, object> row, string? tableAlias = null)
    {
        if (where?.Condition is null)
        {
            return true;
        }

        return EvaluateCondition(where.Condition, Qualify(row, tableAlias));
    }

    /// <summary>
    /// Evaluates a value expression against one table row: a SET value of an UPDATE that holds a subquery. The row is
    /// qualified as <see cref="MatchesWhere"/> qualifies it, so a correlated subquery reads the row being updated.
    /// </summary>
    /// <param name="expression">The expression.</param>
    /// <param name="row">The row, with bare keys.</param>
    /// <param name="tableAlias">The table the statement names.</param>
    /// <returns>The expression's value.</returns>
    internal object? EvaluateRowValue(ExpressionNode expression, Dictionary<string, object> row, string? tableAlias) =>
        EvaluateValue(expression, Qualify(row, tableAlias));

    /// <summary>A table row with each key also written <c>table.column</c>, or the row itself when there is no table name.</summary>
    private static Dictionary<string, object> Qualify(Dictionary<string, object> row, string? tableAlias)
    {
        if (string.IsNullOrEmpty(tableAlias))
        {
            return row;
        }

        var qualified = new Dictionary<string, object>(row.Count * 2, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in row)
        {
            qualified[key] = value;
            qualified[$"{tableAlias}.{key}"] = value;
        }

        return qualified;
    }

    /// <summary>
    /// Whether the executor reads within one statement that writes nothing until every row is evaluated: a subquery that
    /// reads nothing from the enclosing row is run once and its rows reused for every outer row, and a table is read once
    /// and its rows reused by every subquery that reads it. Set for an UPDATE or DELETE whose WHERE or SET holds a
    /// subquery, which the table evaluates in full before it writes: <c>DELETE FROM a WHERE id IN (SELECT aid FROM b)</c>
    /// would otherwise run the subquery once for every row of a, and <c>SET name = (SELECT v FROM b WHERE b.aid =
    /// a.id)</c> read b from storage once for every row of a.
    /// </summary>
    internal bool ReadOncePerStatement { get; init; }

    /// <summary>The rows of each table read under <see cref="ReadOncePerStatement"/>, by table name.</summary>
    private readonly Dictionary<string, List<Dictionary<string, object>>> _tableRows = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The qualified rows of each table read under <see cref="ReadOncePerStatement"/>, by alias and table name.</summary>
    private readonly Dictionary<(string Alias, string Table), List<Dictionary<string, object>>> _qualifiedTableRows = [];

    /// <summary>
    /// A table's rows qualified by its alias and name; under <see cref="ReadOncePerStatement"/> qualified once per
    /// statement (a new list each time, so a caller's filtering never changes the shared one).
    /// </summary>
    private List<Dictionary<string, object>> QualifiedTableRows(
        List<Dictionary<string, object>> rows, string alias, string tableName, bool cacheable)
    {
        if (!ReadOncePerStatement || !cacheable)
        {
            return rows.ConvertAll(row => QualifyRow(row, alias, tableName));
        }

        var key = (alias.ToUpperInvariant(), tableName.ToUpperInvariant());
        if (!_qualifiedTableRows.TryGetValue(key, out var qualified))
        {
            qualified = rows.ConvertAll(row => QualifyRow(row, alias, tableName));
            _qualifiedTableRows[key] = qualified;
        }

        return [.. qualified];
    }

    /// <summary>A table's rows: from storage, or under <see cref="ReadOncePerStatement"/> from the statement's first read.</summary>
    private List<Dictionary<string, object>> ReadTableRows(string name, ITable table, bool includeHidden = false)
    {
        includeHidden |= ReadsHiddenColumns;
        List<Dictionary<string, object>> ReadRows()
        {
            if (includeHidden && table is Table or SingleFileTable)
            {
                return table.SelectIncludingRowId(where: null, orderBy: null, asc: true, _noEncrypt);
            }

            return table.Select(where: null, orderBy: null, asc: true, _noEncrypt);
        }

        if (!ReadOncePerStatement)
        {
            return ReadRows();
        }

        var key = includeHidden ? name + "\u0000hidden" : name;
        if (!_tableRows.TryGetValue(key, out var rows))
        {
            rows = ReadRows();
            _tableRows[key] = rows;
        }

        return rows;
    }

    /// <summary>The rows of each subquery found to be uncorrelated, and null for one found to be correlated.</summary>
    private readonly Dictionary<SelectNode, List<Dictionary<string, object>>?> _subqueryRows = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Runs a subquery for one outer row: once in all when <see cref="ReadOncePerStatement"/> is set and the
    /// subquery reads nothing from the outer row, otherwise for this row — from the subquery's automatic index when it
    /// has one (see <see cref="TryFilterByAutoIndex"/>), which hashes the inner rows once instead of comparing all of
    /// them for every outer row.
    /// </summary>
    private List<Dictionary<string, object>> ExecuteSubquery(SelectNode query, Dictionary<string, object> outerRow)
    {
        if (!ReadOncePerStatement)
        {
            return ExecuteSelect(query, outerRow);
        }

        if (!_subqueryRows.TryGetValue(query, out var rows))
        {
            rows = IsUncorrelated(query) ? ExecuteSelect(query, outerRow: null) : null;
            _subqueryRows[query] = rows;
        }

        return rows ?? ExecuteSelect(query, outerRow);
    }

    /// <summary>
    /// Whether a subquery certainly reads nothing from an enclosing row: it reads tables or CTEs only (no derived table
    /// or nested subquery), and every column it names is qualified by one of them or, unqualified, is a column of one
    /// of them, which is how SQLite resolves a name to the innermost query first. Anything else counts as correlated.
    /// </summary>
    private bool IsUncorrelated(SelectNode query)
    {
        if (query.From is not { Subquery: null, CompoundSubquery: null, WithSubquery: null } from || query.GraphRag is not null)
        {
            return false;
        }

        var scope = new InnerScope();
        foreach (var source in from.Joins.Select(static join => join.Table).Prepend(from))
        {
            if (source.Subquery is not null || source.CompoundSubquery is not null || source.WithSubquery is not null || !AddSourceColumns(source.TableName, scope.Columns))
            {
                return false;
            }

            // An alias replaces the table's name, as in SQLite: in `FROM a AS a2`, `a.id` is the outer row's.
            scope.Names.Add(string.IsNullOrEmpty(source.Alias) ? source.TableName : source.Alias);
        }

        return query.Columns.TrueForAll(column => column.Expression is not null
                ? scope.Covers(column.Expression)
                : scope.Covers(new ColumnReferenceNode { TableAlias = column.TableAlias, ColumnName = column.Name })) &&
            from.Joins.TrueForAll(join => scope.Covers(join.OnCondition)) &&
            scope.Covers(query.Where?.Condition) &&
            (query.GroupBy?.Columns ?? []).TrueForAll(scope.Covers) &&
            scope.Covers(query.Having?.Condition) &&
            (query.OrderBy?.Items ?? []).TrueForAll(item => item.Expression is null && scope.Covers(item.Column));
    }

    /// <summary>The names and columns a subquery's own sources make visible, for <see cref="IsUncorrelated"/>.</summary>
    private sealed class InnerScope
    {
        public HashSet<string> Names { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> Columns { get; } = new(StringComparer.OrdinalIgnoreCase) { "*" };

        /// <summary>Whether an expression names only what the scope makes visible, with no nested subquery.</summary>
        public bool Covers(ExpressionNode? expression) => expression switch
        {
            null or LiteralNode or ParameterNode => true,
            ColumnReferenceNode column => string.IsNullOrEmpty(column.TableAlias)
                ? Columns.Contains(column.ColumnName)
                : Names.Contains(column.TableAlias),
            BinaryExpressionNode binary => Covers(binary.Left) && Covers(binary.Right),
            InExpressionNode inList => inList.Subquery is null && Covers(inList.Expression) && inList.Values.TrueForAll(Covers),
            CaseExpressionNode caseNode => Covers(caseNode.Operand) && Covers(caseNode.Else) &&
                caseNode.Whens.TrueForAll(when => Covers(when.Condition) && Covers(when.Result)),
            FunctionCallNode call => call.Arguments.TrueForAll(Covers),
            _ => false,
        };
    }

    /// <summary>The automatic index plan of each correlated subquery, by its SELECT node; null when none applies.</summary>
    private readonly Dictionary<SelectNode, AutoIndexPlan?> _autoIndexPlans = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// How many correlated-subquery evaluations were answered from an automatic index (monitoring; the tests prove the
    /// index is engaged without depending on a timing).
    /// </summary>
    internal long AutoIndexLookups { get; private set; }

    /// <summary>
    /// The automatic index of a correlated subquery: an equality conjunct in its WHERE compares one of the inner source's
    /// columns with an expression over the enclosing row (<c>inner = outer</c> or <c>outer = inner</c>). The inner rows
    /// are hashed on that column once and each outer row looks up its matches instead of comparing every inner row —
    /// SQLite's automatic index for correlated subqueries.
    /// </summary>
    private sealed class AutoIndexPlan
    {
        /// <summary>Gets the subquery the plan belongs to.</summary>
        public required SelectNode Query { get; init; }

        /// <summary>Gets the subquery's single source.</summary>
        public required FromNode From { get; init; }

        /// <summary>Gets the inner column the equality constrains.</summary>
        public required ColumnReferenceNode InnerColumn { get; init; }

        /// <summary>Gets the expression over the enclosing row the inner column is compared with.</summary>
        public required ExpressionNode OuterExpression { get; init; }

        /// <summary>Gets or sets the index: each key (<see cref="AutoIndexKeys"/>) to the inner rows that carry it.</summary>
        public Dictionary<object, List<Dictionary<string, object>>>? Index { get; set; }
    }

    /// <summary>
    /// Reads the automatic-index plan out of a correlated subquery's WHERE, or null when none applies: the subquery reads
    /// one table or CTE (no join, derived table or graph query), and a top-level AND conjunct compares one of the inner
    /// columns with an expression that names only the enclosing row.
    /// </summary>
    /// <param name="query">The subquery.</param>
    /// <param name="condition">Its WHERE condition.</param>
    /// <returns>The plan, or <see langword="null"/>.</returns>
    private AutoIndexPlan? GetAutoIndexPlan(SelectNode query, ExpressionNode condition)
    {
        if (_autoIndexPlans.TryGetValue(query, out var cached))
        {
            return cached;
        }

        var plan = BuildAutoIndexPlan(query, condition);
        _autoIndexPlans[query] = plan;
        return plan;
    }

    /// <summary>Detects the automatic-index plan of <paramref name="query"/>; see <see cref="GetAutoIndexPlan"/>.</summary>
    private AutoIndexPlan? BuildAutoIndexPlan(SelectNode query, ExpressionNode condition)
    {
        if (query.GraphRag is not null ||
            query.From is not { Subquery: null, CompoundSubquery: null, WithSubquery: null, Joins.Count: 0 } from ||
            string.IsNullOrWhiteSpace(from.TableName))
        {
            return null;
        }

        var innerName = string.IsNullOrWhiteSpace(from.Alias) ? from.TableName : from.Alias;
        var innerColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!AddSourceColumns(from.TableName, innerColumns))
        {
            return null;
        }

        foreach (var conjunct in AndConjuncts(condition))
        {
            if (conjunct is not BinaryExpressionNode { Left: { } left, Right: { } right } comparison ||
                comparison.Operator is not ("=" or "=="))
            {
                continue;
            }

            if (TryInnerColumn(left, innerName, innerColumns, out var innerColumn) &&
                IsOuterOnly(right, innerName, innerColumns))
            {
                return new AutoIndexPlan { Query = query, From = from, InnerColumn = innerColumn, OuterExpression = right };
            }

            if (TryInnerColumn(right, innerName, innerColumns, out innerColumn) &&
                IsOuterOnly(left, innerName, innerColumns))
            {
                return new AutoIndexPlan { Query = query, From = from, InnerColumn = innerColumn, OuterExpression = left };
            }
        }

        return null;
    }

    /// <summary>The top-level AND conjuncts of a condition: what must hold for a row to match, so one of them may drive an index.</summary>
    private static IEnumerable<ExpressionNode> AndConjuncts(ExpressionNode condition)
    {
        var stack = new Stack<ExpressionNode>();
        stack.Push(condition);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node is BinaryExpressionNode { Operator: var op, Left: { } left, Right: { } right } &&
                op.Equals("AND", StringComparison.OrdinalIgnoreCase))
            {
                stack.Push(left);
                stack.Push(right);
            }
            else
            {
                yield return node;
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="expression"/> is a column of the subquery's own source: qualified by its alias or table
    /// name, or unqualified and a column of the source (which SQLite resolves to the innermost query first).
    /// </summary>
    private static bool TryInnerColumn(
        ExpressionNode expression, string innerName, HashSet<string> innerColumns, out ColumnReferenceNode column)
    {
        if (expression is ColumnReferenceNode reference)
        {
            var name = reference.ColumnName.Trim('`', '"', '[', ']');
            if (string.IsNullOrWhiteSpace(reference.TableAlias)
                ? innerColumns.Contains(name)
                : reference.TableAlias.Trim('`', '"', '[', ']').Equals(innerName, StringComparison.OrdinalIgnoreCase))
            {
                column = reference;
                return true;
            }
        }

        column = null!;
        return false;
    }

    /// <summary>
    /// Whether an expression names only the enclosing row: no inner column, aggregate, subquery or graph traversal.
    /// </summary>
    private static bool IsOuterOnly(ExpressionNode expression, string innerName, HashSet<string> innerColumns) => expression switch
    {
        LiteralNode or ParameterNode => true,
        ColumnReferenceNode column => string.IsNullOrWhiteSpace(column.TableAlias)
            ? !innerColumns.Contains(column.ColumnName.Trim('`', '"', '[', ']'))
            : !column.TableAlias.Trim('`', '"', '[', ']').Equals(innerName, StringComparison.OrdinalIgnoreCase),
        BinaryExpressionNode { Left: { } left, Right: { } right } binary => binary.Operator.ToUpperInvariant() is not ("AND" or "OR") &&
            IsOuterOnly(left, innerName, innerColumns) && IsOuterOnly(right, innerName, innerColumns),
        CaseExpressionNode caseNode => IsOuterOnly(caseNode.Operand, innerName, innerColumns) &&
            IsOuterOnly(caseNode.Else, innerName, innerColumns) &&
            caseNode.Whens.TrueForAll(when => IsOuterOnly(when.Condition, innerName, innerColumns) && IsOuterOnly(when.Result, innerName, innerColumns)),
        FunctionCallNode call => !IsAggregateCall(call) && call.Arguments.TrueForAll(argument => IsOuterOnly(argument, innerName, innerColumns)),
        _ => false,
    };

    /// <summary>
    /// The index keys of a value, chosen so that two values <see cref="SqlParser.AreValuesEqual"/> calls equal share a
    /// key: a numeric value gets its exact decimal key and its text key (a numeric and the text that reads as it compare
    /// equal through their text), any other value its upper-cased text. A NULL is not keyed: <c>= NULL</c> is never true.
    /// </summary>
    /// <param name="value">The value to key.</param>
    /// <returns>The keys; empty for a NULL.</returns>
    private static List<object> AutoIndexKeys(object? value)
    {
        if (value is null or DBNull)
        {
            return [];
        }

        var keys = new List<object>(2);
        if (SqlParser.IsNumericTypeForComparison(value))
        {
            try
            {
                keys.Add(("n", Convert.ToDecimal(value, CultureInfo.InvariantCulture)));
            }
            catch (OverflowException)
            {
                // NaN, an infinity or out of decimal's range: the text key below still pairs equal values.
            }
        }

        var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        keys.Add(("s", text.ToUpperInvariant()));
        return keys;
    }

    /// <summary>
    /// Answers a correlated subquery from its automatic index when it has one: the inner rows are hashed on the equality
    /// conjunct's inner column once per statement, each outer row looks up its candidates, and the subquery's own WHERE
    /// still decides on those candidates. Returns false (the caller runs the general path) when no plan applies.
    /// </summary>
    /// <param name="query">The subquery.</param>
    /// <param name="condition">Its WHERE condition.</param>
    /// <param name="outerRow">The enclosing row.</param>
    /// <param name="rows">The subquery's source rows that satisfy the WHERE, filtered by the index.</param>
    /// <returns><see langword="true"/> when the index answered; <see langword="false"/> keeps the general filter.</returns>
    private bool TryFilterByAutoIndex(
        SelectNode query, ExpressionNode condition, Dictionary<string, object> outerRow, out List<Dictionary<string, object>> rows)
    {
        rows = [];
        var plan = GetAutoIndexPlan(query, condition);
        if (plan is null)
        {
            return false;
        }

        var outerValue = EvaluateValue(plan.OuterExpression, outerRow);
        if (outerValue is null or DBNull)
        {
            return true; // `= NULL` is never true: the AND cannot hold for any inner row
        }

        plan.Index ??= BuildAutoIndex(plan);
        HashSet<Dictionary<string, object>> candidates = new(ReferenceEqualityComparer.Instance);
        foreach (var key in AutoIndexKeys(outerValue))
        {
            if (plan.Index.TryGetValue(key, out var bucket))
            {
                foreach (var row in bucket)
                {
                    candidates.Add(row);
                }
            }
        }

        AutoIndexLookups++;
        rows = candidates.Count == 0 ? [] : FilterByWhere([.. candidates], condition, query.From, outerRow);
        return true;
    }

    /// <summary>Builds an automatic index: each inner row under every key of the constrained column's value.</summary>
    /// <param name="plan">The plan.</param>
    /// <returns>The index.</returns>
    private Dictionary<object, List<Dictionary<string, object>>> BuildAutoIndex(AutoIndexPlan plan)
    {
        var innerRows = ResolveSourceRows(plan.From, plan.Query.Columns, outerRow: null);
        var index = new Dictionary<object, List<Dictionary<string, object>>>();
        foreach (var row in innerRows)
        {
            var value = GetValue(row, plan.InnerColumn);
            foreach (var key in AutoIndexKeys(value))
            {
                if (!index.TryGetValue(key, out var bucket))
                {
                    index[key] = bucket = [];
                }

                bucket.Add(row);
            }
        }

        return index;
    }

    /// <summary>
    /// The rows that satisfy a WHERE condition; in a correlated subquery each row is evaluated together with the outer row.
    /// An unqualified name is the inner row's first, as in SQLite. A qualified one is the outer row's whenever its
    /// qualifier names nothing inside: an inner row read <c>FROM a AS a2</c> also carries <c>a.id</c>, and that key hid
    /// the outer row's <c>a.id</c>, so <c>a2.id &lt; a.id</c> compared each row with itself.
    /// </summary>
    private List<Dictionary<string, object>> FilterByWhere(
        List<Dictionary<string, object>> rows, ExpressionNode condition, FromNode? from, Dictionary<string, object>? outerRow)
    {
        if (outerRow is null)
        {
            return rows.FindAll(row => EvaluateCondition(condition, row));
        }

        var innerNames = VisibleSourceNames(from);
        return rows.FindAll(row =>
        {
            var evaluationRow = new Dictionary<string, object>(row, StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in outerRow)
            {
                int dot = key.LastIndexOf('.');
                if (!evaluationRow.ContainsKey(key) || (dot > 0 && !innerNames.Contains(key[..dot])))
                {
                    evaluationRow[key] = value;
                }
            }

            return EvaluateCondition(condition, evaluationRow);
        });
    }

    /// <summary>The names a query's FROM and joins make visible: each source's alias, or its table name when it has none.</summary>
    private static HashSet<string> VisibleSourceNames(FromNode? from)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (from is null)
        {
            return names;
        }

        foreach (var source in from.Joins.Select(static join => join.Table).Prepend(from))
        {
            names.Add(string.IsNullOrWhiteSpace(source.Alias) ? source.TableName : source.Alias);
        }

        return names;
    }

    /// <summary>Adds the columns of a table or CTE in scope to <paramref name="columns"/>; false when there is none of that name.</summary>
    private bool AddSourceColumns(string name, HashSet<string> columns)
    {
        if (_commonTables.TryGetValue(name, out var commonTable))
        {
            columns.UnionWith(commonTable.Columns);
            return true;
        }

        if (_tables.TryGetValue(name, out var table))
        {
            columns.UnionWith(table.Columns);
            return true;
        }

        return false;
    }

    /// <summary>A FROM source whose columns are known, or <see langword="null"/> columns for a wildcard/unverifiable one.</summary>
    private sealed record KnownSource(string Alias, string TableName, HashSet<string>? Columns);

    /// <summary>The pseudo-columns SQLite accepts for a table's rowid even though they are not declared columns.</summary>
    private static readonly HashSet<string> PseudoColumnNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "rowid", "_rowid", "oid", "_rowid_",
    };

    /// <summary>
    /// Refuses a WHERE that names a column none of the query's sources expose: SQLite raises "no such column: xs",
    /// while a row lookup that misses answers SQL NULL and the filter silently matches no row. A correlated reference
    /// is accepted when the outer row carries it; a subquery's own WHERE is validated when that subquery executes.
    /// </summary>
    private void ValidateWhereColumns(ExpressionNode condition, FromNode? from, Dictionary<string, object>? outerRow)
    {
        var sources = new List<KnownSource>();
        bool unverifiable = false;
        if (from is not null)
        {
            CollectSources(from, sources, ref unverifiable);
        }

        if (unverifiable)
        {
            return;
        }

        foreach (var column in ColumnsIn(condition))
        {
            ValidateColumnReference(column, sources, outerRow);
        }
    }

    private void CollectSources(FromNode from, List<KnownSource> sources, ref bool unverifiable)
    {
        CollectKnownSource(from, sources, ref unverifiable);
        foreach (var join in from.Joins)
        {
            CollectKnownSource(join.Table, sources, ref unverifiable);
        }
    }

    private static void ValidateColumnReference(
        ColumnReferenceNode column, List<KnownSource> sources, Dictionary<string, object>? outerRow)
    {
        var name = column.ColumnName;
        // An unqualified "name" that matches no column is SQLite's string literal, never "no such column".
        if (string.IsNullOrWhiteSpace(name) || PseudoColumnNames.Contains(name) ||
            (column.IsDoubleQuoted && string.IsNullOrWhiteSpace(column.TableAlias)))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(column.TableAlias))
        {
            if (SqlParser.TryEvaluateCurrentTimeKeyword(name, out _) ||
                (outerRow is not null && SqlParser.RowHasKey(outerRow, name)) ||
                sources.Any(source => SourceHasColumn(source, name)))
            {
                return;
            }

            throw new InvalidOperationException($"no such column: {name}");
        }

        var qualifier = column.TableAlias;
        var qualifiedName = $"{qualifier}.{name}";
        var matching = sources.Where(source => SourceMatches(source, qualifier)).ToList();
        if (matching.Count == 0)
        {
            if (outerRow is not null && SqlParser.RowHasKey(outerRow, qualifiedName))
            {
                return;
            }

            throw new InvalidOperationException($"no such column: {qualifiedName}");
        }

        if (!matching.Any(source => SourceHasColumn(source, name)))
        {
            throw new InvalidOperationException($"no such column: {qualifiedName}");
        }
    }

    private static bool SourceMatches(KnownSource source, string qualifier) =>
        source.Alias.Equals(qualifier, StringComparison.OrdinalIgnoreCase) ||
        source.TableName.Equals(qualifier, StringComparison.OrdinalIgnoreCase);

    private static bool SourceHasColumn(KnownSource source, string name) =>
        source.Columns is null || source.Columns.Contains(name);

    private void CollectKnownSource(FromNode source, List<KnownSource> sources, ref bool unverifiable)
    {
        var alias = string.IsNullOrWhiteSpace(source.Alias) ? source.TableName : source.Alias;
        if (source.JsonTableFunction is not null)
        {
            // Issue #956: a table-valued JSON function exposes its own columns, and nothing else — SQLite's eight for
            // json_each/json_tree, and SQL Server's key/value/type or WITH list for OPENJSON (issue #1029).
            sources.Add(new KnownSource(
                alias,
                source.TableName,
                new HashSet<string>(source.JsonTableColumnNames, StringComparer.OrdinalIgnoreCase)));
            return;
        }

        if (source.ColumnAliases.Count > 0)
        {
            sources.Add(new KnownSource(
                alias,
                source.TableName,
                new HashSet<string>(source.ColumnAliases, StringComparer.OrdinalIgnoreCase)));
            return;
        }

        if (source.ValuesSubquery is { } values)
        {
            sources.Add(new KnownSource(
                alias,
                source.TableName,
                new HashSet<string>(AstExecutor.ValuesColumnNames(values, null), StringComparer.OrdinalIgnoreCase)));
            return;
        }

        if (source.Subquery is { } subquery)
        {
            if (!TryReadSubqueryColumns(subquery, out var subqueryColumns))
            {
                unverifiable = true;
                return;
            }

            sources.Add(new KnownSource(alias, source.TableName, subqueryColumns));
            return;
        }

        if (string.IsNullOrWhiteSpace(source.TableName))
        {
            unverifiable = true;
            return;
        }

        var columns = KnownTableColumns(source.TableName);
        if (columns is null)
        {
            unverifiable = true;
            return;
        }

        sources.Add(new KnownSource(alias, source.TableName, columns));
    }

    private static bool TryReadSubqueryColumns(SelectNode subquery, out HashSet<string>? columns)
    {
        columns = null;
        if (subquery.Columns.Count == 0 || subquery.Columns.Any(static column => column.IsWildcard))
        {
            return true;
        }

        columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in subquery.Columns)
        {
            var name = !string.IsNullOrWhiteSpace(column.Alias) ? column.Alias : column.Name;
            if (string.IsNullOrWhiteSpace(name))
            {
                return false;
            }

            columns.Add(name);
        }

        return true;
    }

    private HashSet<string>? KnownTableColumns(string tableName)
    {
        if (_commonTables.TryGetValue(tableName, out var commonTable))
        {
            return new HashSet<string>(commonTable.Columns, StringComparer.OrdinalIgnoreCase);
        }

        if (_tables.TryGetValue(tableName, out var table) && table is Table or SingleFileTable)
        {
            // Only the engine's own table implementations expose Columns; a custom ITable (or a strict Moq in a
            // consumer's tests) is not probed, so validation stays out of its way.
            return new HashSet<string>(table.Columns, StringComparer.OrdinalIgnoreCase);
        }

        return null;
    }

    private static IEnumerable<ColumnReferenceNode> ColumnsIn(ExpressionNode? expression)
    {
        if (expression is null)
        {
            yield break;
        }

        var pending = new Stack<ExpressionNode>();
        pending.Push(expression);
        while (pending.Count > 0)
        {
            switch (pending.Pop())
            {
                case ColumnReferenceNode column:
                    yield return column;
                    break;
                case BinaryExpressionNode binary:
                    PushColumnChildren(pending, binary.Left, binary.Right);
                    break;
                case FunctionCallNode call:
                    for (int i = call.Arguments.Count - 1; i >= 0; i--)
                    {
                        pending.Push(call.Arguments[i]);
                    }

                    break;
                case CaseExpressionNode caseExpression:
                    PushColumnChildren(pending, caseExpression.Operand, caseExpression.Else);
                    foreach (var when in caseExpression.Whens)
                    {
                        PushColumnChildren(pending, when.Condition, when.Result);
                    }

                    break;
                case InExpressionNode inExpression:
                    PushColumnChildren(pending, inExpression.Expression);
                    for (int i = inExpression.Values.Count - 1; i >= 0; i--)
                    {
                        pending.Push(inExpression.Values[i]);
                    }

                    break;
                case WindowFunctionNode window:
                    pending.Push(window.Call);
                    break;
            }
        }
    }

    private static void PushColumnChildren(Stack<ExpressionNode> pending, params ExpressionNode?[] nodes)
    {
        for (int i = nodes.Length - 1; i >= 0; i--)
        {
            if (nodes[i] is { } node)
            {
                pending.Push(node);
            }
        }
    }

    private List<Dictionary<string, object>> ExecuteSelect(SelectNode selectNode, Dictionary<string, object>? outerRow)
    {
        ArgumentNullException.ThrowIfNull(selectNode);

        // SQLite's "no such column", before the first row is read (AstExecutor.ColumnScope). A correlated subquery
        // was checked with the statement that encloses it.
        if (outerRow is null)
        {
            ThrowIfUnknownColumn(selectNode);
        }

        if (selectNode.Where?.Condition is { } whereCondition)
        {
            ValidateWhereColumns(whereCondition, selectNode.From, outerRow);
        }

        // A correlated subquery with an equality between an inner column and the enclosing row is answered from its
        // automatic index (SQLite's automatic index): the inner rows are hashed once and each outer row looks up its
        // candidates, so a correlated subquery no longer compares every inner row for every outer row.
        List<Dictionary<string, object>> sourceRows;
        bool whereApplied = false;
        if (outerRow is not null && selectNode.Where?.Condition is { } correlatedCondition &&
            (TryFilterByAutoIndex(selectNode, correlatedCondition, outerRow, out var indexedRows) ||
                TryFilterStandaloneSources(selectNode, correlatedCondition, outerRow, out indexedRows)))
        {
            sourceRows = indexedRows;
            whereApplied = true;
        }
        else if (outerRow is null && this.TryFilterByJsonPathIndex(selectNode, out var jsonPathRows))
        {
            // Issue #957: the WHERE's JSON path equality is answered from a declared JSON path index on exactly that
            // column and path; the resulting rows are already filtered by the WHERE, so it needs no second pass.
            sourceRows = jsonPathRows;
            whereApplied = true;
        }
        else
        {
            sourceRows = ResolveSourceRows(selectNode.From, selectNode.Columns, outerRow);
        }

        if (!whereApplied && selectNode.Where?.Condition is { } condition)
        {
            sourceRows = FilterByWhere(sourceRows, condition, selectNode.From, outerRow);
        }


        // Aggregation happens before ORDER BY / LIMIT, and produces one row per group (or one row in total when the
        // statement has no GROUP BY) — the shapes issue #685 rows 3 and 5 ask for: a correlated COUNT(*) subquery and a
        // GROUP_CONCAT projection. Without this branch an aggregate column was evaluated per row, so the aggregate was
        // silently ignored.
        // GROUP BY and HAVING group too, aggregate or not: SELECT a.id FROM … GROUP BY a.id returned every row.
        // An aggregate inside an expression item (CASE WHEN COUNT(*) > 3 …, SUM(CASE …)) aggregates too: it was evaluated
        // per row, so the statement answered one row per source row.
        if (selectNode.Columns.Exists(IsAggregateItem) ||
            selectNode.GroupBy?.Columns is { Count: > 0 } ||
            selectNode.Having is not null)
        {
            DeclareWindowCalls(selectNode);
            var groups = ApplyAggregateProjection(sourceRows, selectNode);
            var aggregated = ApplyAggregateOrderBy(groups, selectNode.OrderBy);
            if (selectNode.IsDistinct)
            {
                aggregated = SqlParser.RemoveDuplicateRows(aggregated);
            }

            return ApplySelectWindowing(aggregated, selectNode, rowsAreProjected: true);
        }

        // Window functions read the rows the WHERE kept, before ORDER BY, DISTINCT and LIMIT.
        sourceRows = ApplyWindowFunctions(sourceRows, selectNode);
        sourceRows = ApplyOrderBy(sourceRows, selectNode.OrderBy, keyFor: item => AliasOrderKey(item, selectNode.Columns, selectNode.From));

        // SELECT DISTINCT compares the projected rows: the source rows were compared whole, so SELECT DISTINCT aid FROM b
        // kept a row for every (aid, v) pair. The rows are sorted first, so the first of each set of duplicates is kept in
        // the ORDER BY's order, and LIMIT and OFFSET count the rows that remain.
        if (selectNode.IsDistinct)
        {
            var projected = SqlParser.RemoveDuplicateRows(ApplyProjection(sourceRows, selectNode.Columns, selectNode.From, outerRow));
            return ApplySelectWindowing(projected, selectNode, rowsAreProjected: true);
        }

        sourceRows = ApplySelectWindowing(sourceRows, selectNode, rowsAreProjected: false);

        return ApplyProjection(sourceRows, selectNode.Columns, selectNode.From, outerRow);
    }

    /// <summary>Applies a SELECT's OFFSET/LIMIT/FETCH paging, with WITH TIES keys over the requested row shape.</summary>
    private List<Dictionary<string, object>> ApplySelectWindowing(
        List<Dictionary<string, object>> rows, SelectNode selectNode, bool rowsAreProjected)
    {
        IReadOnlyList<Func<Dictionary<string, object>, object?>>? keys = null;
        if (selectNode.WithTies)
        {
            Func<OrderByItem, Func<Dictionary<string, object>, object?>?>? keyFor = null;
            if (!rowsAreProjected)
            {
                keyFor = item => AliasOrderKey(item, selectNode.Columns, selectNode.From);
            }

            keys = OrderKeySelectors(selectNode.OrderBy, rowsAreProjected, keyFor);
        }

        return ApplyWindowing(
            rows, selectNode.Offset, selectNode.Limit, selectNode.WithTies, keys, selectNode.LimitPercent);
    }

    /// <summary>
    /// Executes a set operation (UNION, UNION ALL, INTERSECT, EXCEPT) and returns the combined results.
    /// </summary>
    public List<Dictionary<string, object>> ExecuteSetOperation(SetOperationNode setOp) => ExecuteSetOperation(setOp, outerRow: null);

    /// <summary>
    /// Executes a statement with a WITH clause: each common table expression is evaluated in order (a later one, and the
    /// outer query with its subqueries, reads the earlier ones by name), then the outer query.
    /// </summary>
    /// <param name="with">The statement.</param>
    /// <returns>The outer query's rows.</returns>
    public List<Dictionary<string, object>> ExecuteWith(WithNode with)
    {
        EvaluateCommonTableExpressions(with);
        return ExecuteQuery(with.OuterQuery);
    }

    /// <summary>
    /// Executes the WITH clause of a subquery (<c>(WITH c AS (…) SELECT …)</c>): its CTEs are evaluated into the
    /// subquery's own scope — they may shadow an enclosing statement's CTE of the same name, and the enclosing binding
    /// is back once the subquery has answered — then the clause's outer query runs, seeing the enclosing row when the
    /// subquery is correlated.
    /// </summary>
    /// <param name="with">The clause.</param>
    /// <param name="outerRow">The row of the enclosing query, or <see langword="null"/>.</param>
    /// <returns>The clause's outer query's rows.</returns>
    private List<Dictionary<string, object>> ExecuteWithSubquery(WithNode with, Dictionary<string, object>? outerRow)
    {
        List<(string Name, bool Existed, (List<Dictionary<string, object>> Rows, List<string> Columns) Binding)> shadowed = [];
        foreach (var cteName in with.CommonTableExpressions.Select(cte => cte.Name))
        {
            bool existed = _commonTables.TryGetValue(cteName, out var previous);
            shadowed.Add((cteName, existed, previous));
            _commonTables.Remove(cteName);
        }

        try
        {
            EvaluateCommonTableExpressions(with, outerRow);
            return ExecuteQuery(with.OuterQuery, outerRow);
        }
        finally
        {
            foreach (var (name, existed, binding) in shadowed)
            {
                if (existed)
                {
                    _commonTables[name] = binding;
                }
                else
                {
                    _commonTables.Remove(name);
                }
            }
        }
    }

    /// <summary>
    /// Evaluates the common table expressions of <paramref name="with"/>, in order, into this executor's scope: a later
    /// CTE and the statement that follows the clause (with its subqueries) read an earlier one by name. Used by
    /// <see cref="ExecuteWith"/> and by <c>SqlParser</c> for a WITH clause that precedes an INSERT, UPDATE or DELETE. A
    /// clause inside a subquery passes the enclosing row, so a correlated CTE reads the outer columns (<see cref="ExecuteWithSubquery"/>).
    /// </summary>
    /// <param name="with">The WITH clause.</param>
    /// <param name="outerRow">The row of the enclosing query, or <see langword="null"/>.</param>
    internal void EvaluateCommonTableExpressions(WithNode with, Dictionary<string, object>? outerRow = null)
    {
        ArgumentNullException.ThrowIfNull(with);

        var ctes = with.CommonTableExpressions;
        for (int i = 0; i < ctes.Count; i++)
        {
            var cte = ctes[i];

            // A CTE that reads its own name is recursive with or without the RECURSIVE keyword, as in SQLite. The last
            // one may be read only as far as the outer query's LIMIT needs (OuterLimitReached).
            List<Dictionary<string, object>> rows;
            if (ReadsTable(cte.Query, cte.Name))
            {
                var outerLimitReached = i == ctes.Count - 1 ? OuterLimitReached(with.OuterQuery, cte) : null;
                rows = EvaluateRecursiveCte(cte, outerLimitReached, outerRow);
            }
            else
            {
                rows = NameCteColumns(cte, ExecuteQuery(cte.Query, outerRow));
            }

            _commonTables[cte.Name] = (rows, CteColumns(cte, rows));
        }
    }

    private List<Dictionary<string, object>> ExecuteQuery(SqlNode query) => ExecuteQuery(query, outerRow: null);

    private List<Dictionary<string, object>> ExecuteQuery(SqlNode query, Dictionary<string, object>? outerRow) => query switch
    {
        SelectNode select => ExecuteSelect(select, outerRow),
        SetOperationNode setOperation => ExecuteSetOperation(setOperation, outerRow),
        ValuesNode values => ExecuteValues(values, outerRow),
        _ => throw new InvalidOperationException($"A {query.GetType().Name} is not a query."),
    };

    /// <summary>Whether a SELECT or one arm of a set operation reads <paramref name="name"/> in its FROM or a JOIN.</summary>
    private static bool ReadsTable(SqlNode query, string name) => query switch
    {
        SelectNode select => SelectReadsTable(select, name),
        SetOperationNode setOperation => CteArms(setOperation).Exists(arm => SelectReadsTable(arm.Arm, name)),
        _ => false,
    };

    /// <summary>
    /// For an outer query that ends a recursive CTE's rows as SQLite does when it reads the CTE lazily, a test of whether
    /// the rows produced so far already give the outer query all its rows; otherwise null. That holds when the outer
    /// query has a LIMIT and keeps the CTE's row order: it reads the CTE alone, and has no ORDER BY, grouping,
    /// aggregate, window or subquery, any of which may need every row. Its answer over the first rows is then the start
    /// of its answer over all of them, so <c>WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r) SELECT n
    /// FROM r LIMIT 5</c> ends after five rows. It was refused at the row limit.
    /// </summary>
    /// <param name="outer">The statement's outer query.</param>
    /// <param name="cte">The recursive CTE, the statement's last.</param>
    private Func<List<Dictionary<string, object>>, List<string>, bool>? OuterLimitReached(SqlNode outer, CommonTableExpressionNode cte)
    {
        if (cte.Query is SetOperationNode { OrderBy.Items.Count: > 0 } ||
            outer is not SelectNode { Limit: int limit, GraphRag: null, Having: null, From: { Subquery: null, CompoundSubquery: null, WithSubquery: null, Joins.Count: 0 } from } select ||
            select.OrderBy is { Items.Count: > 0 } ||
            select.GroupBy is { Columns.Count: > 0 } ||
            !string.Equals(from.TableName, cte.Name, StringComparison.OrdinalIgnoreCase) ||
            !select.Columns.TrueForAll(static column => column.AggregateFunction is null && column.WindowFunction is null && IsRowLocal(column.Expression)) ||
            !IsRowLocal(select.Where?.Condition))
        {
            return null;
        }

        return (rows, columns) =>
        {
            _commonTables[cte.Name] = (rows, columns);
            return ExecuteSelect(select).Count >= limit;
        };
    }

    /// <summary>
    /// Whether an expression reads only the current row: no aggregate, subquery or graph traversal, which may read the
    /// whole table.
    /// </summary>
    private static bool IsRowLocal(ExpressionNode? expression) => expression switch
    {
        null or LiteralNode or ColumnReferenceNode or ParameterNode => true,
        BinaryExpressionNode binary => IsRowLocal(binary.Left) && IsRowLocal(binary.Right),
        InExpressionNode inList => inList.Subquery is null && IsRowLocal(inList.Expression) && inList.Values.TrueForAll(IsRowLocal),
        CaseExpressionNode caseNode => IsRowLocal(caseNode.Operand) && IsRowLocal(caseNode.Else) &&
            caseNode.Whens.TrueForAll(static when => IsRowLocal(when.Condition) && IsRowLocal(when.Result)),
        FunctionCallNode call => !IsAggregateCall(call) && call.Arguments.TrueForAll(IsRowLocal),
        _ => false,
    };

    private static bool SelectReadsTable(SelectNode select, string name) =>
        select.From is { } from &&
        (string.Equals(from.TableName, name, StringComparison.OrdinalIgnoreCase) ||
         from.Joins.Exists(join => string.Equals(join.Table.TableName, name, StringComparison.OrdinalIgnoreCase)));

    /// <summary>The arms of a set operation, in order, each with the operator that joins it to the arms before it.</summary>
    private static List<(SetOperationType Operation, SelectNode Arm)> CteArms(SetOperationNode setOperation)
    {
        var arms = new List<(SetOperationType Operation, SelectNode Arm)>
        {
            (SetOperationType.UnionAll, setOperation.Left),
            (setOperation.Operation, setOperation.Right),
        };
        arms.AddRange(setOperation.FollowingArms);
        return arms;
    }

    /// <summary>
    /// A recursive CTE, evaluated as SQLite evaluates one: the arms that do not read the CTE give the first rows; each
    /// recursive arm is then run against the rows the previous step added, until a step adds none. With UNION a row
    /// already produced is not added again (which ends a cycle); with UNION ALL every row is kept. A LIMIT on the CTE's
    /// query ends the recursion once that many rows are produced, and so does <paramref name="outerLimitReached"/>: it is
    /// asked when the row count reaches 1, 2, 4, 8 and so on, so the outer query runs a handful of times.
    /// </summary>
    private List<Dictionary<string, object>> EvaluateRecursiveCte(
        CommonTableExpressionNode cte,
        Func<List<Dictionary<string, object>>, List<string>, bool>? outerLimitReached = null,
        Dictionary<string, object>? outerRow = null)
    {
        var (compound, arms, firstRecursive) = RecursiveCteArms(cte);
        bool distinct = arms[firstRecursive].Operation == SetOperationType.Union;

        var result = NameCteColumns(cte, ExecuteAnchorArms(arms, firstRecursive, outerRow));
        var columns = CteColumns(cte, result);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (distinct)
        {
            result = result.FindAll(row => seen.Add(SqlParser.DistinctRowKey(row)));
        }

        int? wanted = compound.Limit + (compound.Offset ?? 0);
        int nextCheck = 1;
        var step = result;
        while (step.Count > 0 && (wanted is null || result.Count < wanted))
        {
            if (outerLimitReached is not null && result.Count >= nextCheck)
            {
                nextCheck = result.Count * 2;
                if (outerLimitReached(result, columns))
                {
                    break;
                }
            }

            step = ExecuteRecursiveArms(cte.Name, step, arms, firstRecursive, columns, outerRow);
            if (distinct)
            {
                step = step.FindAll(row => seen.Add(SqlParser.DistinctRowKey(row)));
            }

            result.AddRange(step);
            if (result.Count > MaxRecursiveRows)
            {
                throw new InvalidOperationException(
                    $"The recursive common table expression '{cte.Name}' produced more than {MaxRecursiveRows} rows; " +
                    "end the recursion with a condition in its recursive SELECT or a LIMIT in its query.");
            }
        }

        _commonTables.Remove(cte.Name);
        result = ApplyOrderBy(result, compound.OrderBy, rowsAreProjected: true);
        return ApplyWindowing(result, compound.Offset, compound.Limit);
    }

    /// <summary>
    /// A recursive CTE's set operation, its arms and the index of the first arm that reads the CTE, checked as SQLite
    /// checks them: the anchor arms come first, every arm after them reads the CTE, and they are joined by UNION or
    /// UNION ALL.
    /// </summary>
    private static (SetOperationNode Compound, List<(SetOperationType Operation, SelectNode Arm)> Arms, int FirstRecursive)
        RecursiveCteArms(CommonTableExpressionNode cte)
    {
        if (cte.Query is not SetOperationNode compound)
        {
            throw new InvalidOperationException($"circular reference: {cte.Name}");
        }

        var arms = CteArms(compound);
        int firstRecursive = arms.FindIndex(arm => SelectReadsTable(arm.Arm, cte.Name));
        if (firstRecursive == 0 || arms.Skip(firstRecursive).Any(arm => !SelectReadsTable(arm.Arm, cte.Name)))
        {
            throw new InvalidOperationException($"circular reference: {cte.Name}");
        }

        if (arms[firstRecursive].Operation is not (SetOperationType.Union or SetOperationType.UnionAll))
        {
            throw new InvalidOperationException($"recursive aggregate queries not supported: {cte.Name}");
        }

        return (compound, arms, firstRecursive);
    }

    /// <summary>
    /// The anchor arms' rows, combined by their own operators, under the first arm's column names. In a correlated
    /// subquery the arms read the enclosing row (<paramref name="outerRow"/>), as a non-recursive CTE's query does.
    /// </summary>
    private List<Dictionary<string, object>> ExecuteAnchorArms(
        List<(SetOperationType Operation, SelectNode Arm)> arms, int firstRecursive, Dictionary<string, object>? outerRow)
    {
        var rows = ExecuteSelect(arms[0].Arm, outerRow).ConvertAll(BareRow);
        var names = rows.Count > 0 ? rows[0].Keys.ToList() : null;
        foreach (var (operation, arm) in arms.Take(firstRecursive).Skip(1))
        {
            var armRows = ExecuteSelect(arm, outerRow).ConvertAll(BareRow);
            names ??= armRows.Count > 0 ? armRows[0].Keys.ToList() : null;
            rows = CombineSetOperation(operation, rows, names is null ? armRows : armRows.ConvertAll(row => RenameByPosition(row, names)));
        }

        return rows;
    }

    /// <summary>
    /// One step of a recursive CTE: every recursive arm run against the rows the previous step added. With one recursive
    /// arm it reads them all at once. With more, it reads them a row at a time, every arm on one row before the next row,
    /// as SQLite's queue does; running each arm over the whole step put <c>x*2</c> of every row before <c>x*2+1</c> of
    /// any, so the rows came out in another order.
    /// </summary>
    private List<Dictionary<string, object>> ExecuteRecursiveArms(
        string cteName,
        List<Dictionary<string, object>> previous,
        List<(SetOperationType Operation, SelectNode Arm)> arms,
        int firstRecursive,
        List<string> columns,
        Dictionary<string, object>? outerRow)
    {
        var added = new List<Dictionary<string, object>>();
        if (arms.Count - firstRecursive == 1)
        {
            _commonTables[cteName] = (previous, columns);
            added.AddRange(ExecuteSelect(arms[firstRecursive].Arm, outerRow).Select(row => RenameByPosition(BareRow(row), columns)));
            return added;
        }

        foreach (var row in previous)
        {
            _commonTables[cteName] = ([row], columns);
            foreach (var (_, arm) in arms.Skip(firstRecursive))
            {
                added.AddRange(ExecuteSelect(arm, outerRow).Select(result => RenameByPosition(BareRow(result), columns)));
            }
        }

        return added;
    }

    /// <summary>
    /// A CTE's rows under its column names: the bare names its query produced, or its column list by position. A column
    /// list of another length is refused, as SQLite refuses it.
    /// </summary>
    private static List<Dictionary<string, object>> NameCteColumns(CommonTableExpressionNode cte, List<Dictionary<string, object>> rows)
    {
        var bare = rows.ConvertAll(BareRow);
        if (cte.ColumnNames.Count == 0)
        {
            return bare;
        }

        if (bare.Count > 0 && bare[0].Count != cte.ColumnNames.Count)
        {
            throw new InvalidOperationException(
                $"table {cte.Name} has {bare[0].Count} values for {cte.ColumnNames.Count} columns");
        }

        return bare.ConvertAll(row => RenameByPosition(row, cte.ColumnNames));
    }

    private static List<string> CteColumns(CommonTableExpressionNode cte, List<Dictionary<string, object>> rows)
    {
        if (cte.ColumnNames.Count > 0)
        {
            return cte.ColumnNames;
        }

        if (rows.Count > 0)
        {
            return [.. rows[0].Keys];
        }

        return cte.Query is SelectNode select && !select.Columns.Exists(static c => c.IsWildcard)
            ? select.Columns.ConvertAll(static c => c.Alias ?? c.Name)
            : [];
    }

    /// <summary>
    /// A row's value for one GROUP BY term: the column, or — when the term names a select-list alias and no column of
    /// the row — that item's expression, as SQLite reads it. `CASE … END AS s … GROUP BY s` read a column s that no row
    /// has, so every row fell into one group.
    /// </summary>
    private object? GroupValue(Dictionary<string, object> row, ColumnReferenceNode column, List<ColumnNode> selectColumns)
    {
        if (string.IsNullOrWhiteSpace(column.TableAlias) && !SqlParser.RowHasKey(row, column.ColumnName) &&
            selectColumns.Find(c => c.Expression is not null &&
                                    string.Equals(c.Alias, column.ColumnName, StringComparison.OrdinalIgnoreCase)) is { } aliased)
        {
            return EvaluateExpression(aliased.Expression!, row);
        }

        return GetValue(row, column);
    }

    /// <summary>
    /// The sources of a FROM with joins, in order, each with its alias and the columns it declares: a table's, a CTE's, or a
    /// derived table's select list. <see langword="null"/> when a source's columns are not known (a set operation, or a
    /// derived table that selects <c>*</c>).
    /// </summary>
    private List<(string Alias, IReadOnlyList<string> Columns)>? StarSources(FromNode from)
    {
        var firstColumns = StarSourceColumns(from);
        if (firstColumns is null)
        {
            return null;
        }

        var sources = new List<(string Alias, IReadOnlyList<string> Columns)> { (StarSourceAlias(from), firstColumns) };
        foreach (var join in from.Joins)
        {
            var rightColumns = StarSourceColumns(join.Table);
            if (rightColumns is null)
            {
                return null;
            }

            // A NATURAL or USING join answers its shared column once, from the left side: SQLite's `SELECT *` does
            // not repeat the right side's copy.
            if (join.IsNatural || join.UsingColumns.Count > 0)
            {
                var pairs = JoinColumns.Resolve(join.IsNatural, join.UsingColumns, sources, rightColumns);
                if (pairs.Count > 0)
                {
                    var hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var pair in pairs)
                    {
                        hidden.Add(pair.RightColumn);
                    }

                    rightColumns = [.. rightColumns.Where(column => !hidden.Contains(column))];
                }
            }

            sources.Add((StarSourceAlias(join.Table), rightColumns));
        }

        return sources;
    }

    /// <summary>The alias a source's columns are keyed by in a joined row: its alias, or its table name when it has none.</summary>
    private static string StarSourceAlias(FromNode source) =>
        string.IsNullOrWhiteSpace(source.Alias) ? source.TableName : source.Alias;

    /// <summary>A source's declared columns for <see cref="StarSources"/>: a table's, a CTE's, or a derived table's select list.</summary>
    private IReadOnlyList<string>? StarSourceColumns(FromNode source)
    {
        if (source.ColumnAliases.Count > 0)
        {
            return source.ColumnAliases;
        }

        if (source.JsonTableFunction is not null)
        {
            // Issue #956: json_each and json_tree declare the same eight columns whatever the document is; OPENJSON
            // declares key/value/type or the columns its WITH clause names (issue #1029).
            return source.JsonTableColumnNames;
        }

        if (source.ValuesSubquery is { } values)
        {
            return AstExecutor.ValuesColumnNames(values, null);
        }

        if (source.CompoundSubquery is not null || source.WithSubquery is not null)
        {
            return null;
        }

        if (source.Subquery is { } subquery)
        {
            return DerivedTableColumns(subquery);
        }

        if (_commonTables.TryGetValue(source.TableName, out var cte))
        {
            return cte.Columns;
        }

        return _tables.TryGetValue(source.TableName, out var table) ? table.Columns : null;
    }

    /// <summary>
    /// A derived table's columns: its select list's names, or, when the list is a single unqualified <c>*</c> (a view
    /// defined as <c>SELECT * FROM t</c>), its own sources' columns. Null when another star leaves them unknown.
    /// </summary>
    private IReadOnlyList<string>? DerivedTableColumns(SelectNode subquery)
    {
        if (subquery.Columns is [{ IsWildcard: true, TableAlias: null or "" }] && subquery.From is { } inner)
        {
            return StarSources(inner) is { } innerSources
                ? [.. innerSources.SelectMany(static s => s.Columns)
                    .Where(static c => !Constants.PersistenceConstants.IsHiddenInternalColumnName(c))]
                : null;
        }

        return subquery.Columns.Exists(static c => c.IsWildcard)
            ? null
            : subquery.Columns.ConvertAll(static c => c.Alias ?? c.Name);
    }

    /// <summary>
    /// Writes each <c>t.*</c> item as the columns of source <c>t</c>, in order: a table's, a CTE's or a derived table's
    /// own list, or, for a derived table that selects <c>*</c> itself, the <c>t.</c> keys its rows carry. The hidden
    /// storage columns are not among them, as they are not among <c>*</c>'s.
    /// </summary>
    /// <exception cref="InvalidOperationException">No source of the FROM clause is called <c>t</c>.</exception>
    private List<ColumnNode> ExpandQualifiedWildcards(
        List<ColumnNode> columns, FromNode from, List<Dictionary<string, object>> rows)
    {
        var expanded = new List<ColumnNode>(columns.Count + 4);
        foreach (var column in columns)
        {
            if (!column.IsWildcard || string.IsNullOrEmpty(column.TableAlias))
            {
                expanded.Add(column);
                continue;
            }

            var alias = column.TableAlias;
            var source = from.Joins.Select(static j => j.Table).Prepend(from)
                .FirstOrDefault(candidate => StarSourceAlias(candidate).Equals(alias, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException(SqlErrors.NoSuchTable(alias));

            expanded.AddRange((StarSourceColumns(source) ?? QualifiedKeys(rows, alias))
                .Where(static name => !Constants.PersistenceConstants.IsHiddenInternalColumnName(name))
                .Select(name => new ColumnNode { TableAlias = alias, Name = name, Position = column.Position }));
        }

        return expanded;

        static List<string> QualifiedKeys(List<Dictionary<string, object>> rows, string alias)
        {
            var prefix = alias + ".";
            return rows.Count == 0
                ? []
                : [.. rows[0].Keys
                    .Where(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                        key.IndexOf('.', prefix.Length) < 0)
                    .Select(key => key[prefix.Length..])];
        }
    }

    /// <summary>A joined row's columns for <c>SELECT *</c>: each source's columns, keyed alias.column, the row id left out.</summary>
    private static Dictionary<string, object> ProjectStarOverSources(
        Dictionary<string, object> row, List<(string Alias, IReadOnlyList<string> Columns)> sources)
    {
        var output = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (var (alias, sourceColumns) in sources)
        {
            foreach (var column in sourceColumns)
            {
                if (Constants.PersistenceConstants.IsHiddenInternalColumnName(column))
                {
                    continue;
                }

                var key = $"{alias}.{column}";
                output.TryAdd(key, row.TryGetValue(key, out var value) ? value : DBNull.Value);
            }
        }

        return output;
    }

    /// <summary>A row under bare column names (<c>a.id</c> → <c>id</c>), the first of two equal names kept.</summary>
    private static Dictionary<string, object> BareRow(Dictionary<string, object> row)
    {
        var bare = new Dictionary<string, object>(row.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in row)
        {
            var dot = key.LastIndexOf('.');
            var name = (dot >= 0 && dot < key.Length - 1 ? key[(dot + 1)..] : key).Trim('`', '"', '[', ']');
            bare.TryAdd(name, value);
        }

        return bare;
    }

    /// <summary>Executes a set operation, its arms seeing <paramref name="outerRow"/> as a correlated subquery's do.</summary>
    /// <param name="setOp">The set operation.</param>
    /// <param name="outerRow">The row of the enclosing query, for a set operation in a correlated subquery.</param>
    private List<Dictionary<string, object>> ExecuteSetOperation(SetOperationNode setOp, Dictionary<string, object>? outerRow)
    {
        ArgumentNullException.ThrowIfNull(setOp);

        // The arms are matched by position, as SQLite matches them, and the result takes the first arm's column names.
        // They were matched by name: the rows of `SELECT aid FROM b UNION SELECT id FROM a` were compared with their
        // names (aid:1 is not id:1), so every right-hand row was kept, as a NULL under `aid`; `UNION SELECT 9` was
        // dropped; INTERSECT found nothing in common and EXCEPT removed nothing.
        var combined = ExecuteSelect(setOp.Left, outerRow);
        var arity = setOp.Left.Columns.Exists(static c => c.IsWildcard) ? (int?)null : setOp.Left.Columns.Count;
        var names = combined.Count > 0 ? combined[0].Keys.ToList() : null;

        var arms = new List<(SetOperationType Operation, SelectNode Arm)> { (setOp.Operation, setOp.Right) };
        arms.AddRange(setOp.FollowingArms);
        foreach (var (operation, arm) in arms)
        {
            var armRows = ExecuteSelect(arm, outerRow);
            var armArity = arm.Columns.Exists(static c => c.IsWildcard) ? (int?)null : arm.Columns.Count;
            if (arity is not null && armArity is not null && arity != armArity)
            {
                throw new InvalidOperationException(
                    $"SELECTs to the left and right of {SetOperationKeyword(operation)} do not have the same number of result columns");
            }

            names ??= armRows.Count > 0 ? armRows[0].Keys.ToList() : null;
            if (names is not null)
            {
                armRows = [.. armRows.Select(row => RenameByPosition(row, names))];
            }

            combined = CombineSetOperation(operation, combined, armRows);
        }

        combined = ApplyOrderBy(combined, setOp.OrderBy, rowsAreProjected: true);
        combined = ApplyWindowing(
            combined,
            setOp.Offset,
            setOp.Limit,
            setOp.WithTies,
            setOp.WithTies
                ? OrderKeySelectors(setOp.OrderBy, rowsAreProjected: true, keyFor: null)
                : null,
            setOp.LimitPercent);

        return combined;
    }

    private static string SetOperationKeyword(SetOperationType operation) => operation switch
    {
        SetOperationType.UnionAll => "UNION ALL",
        SetOperationType.Intersect => "INTERSECT",
        SetOperationType.IntersectAll => "INTERSECT ALL",
        SetOperationType.Except => "EXCEPT",
        SetOperationType.ExceptAll => "EXCEPT ALL",
        _ => "UNION",
    };

    /// <summary>The row's values, in order, under <paramref name="names"/>: an arm's columns as the first arm names them.</summary>
    private static Dictionary<string, object> RenameByPosition(Dictionary<string, object> row, List<string> names)
    {
        var renamed = new Dictionary<string, object>(names.Count, StringComparer.OrdinalIgnoreCase);
        int i = 0;
        foreach (var value in row.Values)
        {
            if (i >= names.Count)
            {
                break;
            }

            renamed[names[i++]] = value;
        }

        return renamed;
    }

    /// <summary>
    /// Combines the result so far with one more arm. UNION, INTERSECT and EXCEPT answer distinct rows, compared as
    /// SELECT DISTINCT compares them (a NULL equals a NULL, 1 equals 1.0 but not '1'); UNION ALL keeps every row.
    /// </summary>
    private static List<Dictionary<string, object>> CombineSetOperation(
        SetOperationType operation,
        List<Dictionary<string, object>> left,
        List<Dictionary<string, object>> right)
    {
        switch (operation)
        {
            case SetOperationType.UnionAll:
                return [.. left, .. right];
            case SetOperationType.Union:
                return SqlParser.RemoveDuplicateRows([.. left, .. right]);
            case SetOperationType.Intersect:
            case SetOperationType.Except:
                var rightKeys = new HashSet<string>(right.Select(SqlParser.DistinctRowKey), StringComparer.Ordinal);
                var keep = operation == SetOperationType.Intersect;
                return SqlParser.RemoveDuplicateRows([.. left.Where(row => rightKeys.Contains(SqlParser.DistinctRowKey(row)) == keep)]);
            case SetOperationType.IntersectAll:
                return CombineMultiset(left, right, keepMatching: true);
            case SetOperationType.ExceptAll:
                return CombineMultiset(left, right, keepMatching: false);
            default:
                throw new NotSupportedException($"Set operation '{operation}' is not supported.");
        }
    }

    /// <summary>
    /// Multiset INTERSECT ALL / EXCEPT ALL: each left row consumes one matching right row; INTERSECT ALL keeps it when
    /// it found one, EXCEPT ALL keeps it when it found none. Duplicates are counted, not deduplicated.
    /// </summary>
    private static List<Dictionary<string, object>> CombineMultiset(
        List<Dictionary<string, object>> left,
        List<Dictionary<string, object>> right,
        bool keepMatching)
    {
        var rightCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in right)
        {
            var key = SqlParser.DistinctRowKey(row);
            rightCounts[key] = rightCounts.GetValueOrDefault(key) + 1;
        }

        var result = new List<Dictionary<string, object>>();
        foreach (var row in left)
        {
            var key = SqlParser.DistinctRowKey(row);
            bool matched = rightCounts.TryGetValue(key, out var count) && count > 0;
            if (matched)
            {
                rightCounts[key] = count - 1;
            }

            if (matched == keepMatching)
            {
                result.Add(row);
            }
        }

        return result;
    }

    private List<Dictionary<string, object>> ResolveSourceRows(
        FromNode? from,
        List<ColumnNode> columns,
        Dictionary<string, object>? outerRow = null)
    {
        // A SELECT without FROM reads one row, as in SQLite: `SELECT 9` as an arm of a UNION answered nothing. In a
        // correlated subquery the row carries the enclosing row's columns, so a FROM-less CTE of a subquery
        // (`(WITH c(v) AS (SELECT id + 10) …)`) — or `(SELECT id + 10)` — reads the outer columns as SQLite does.
        if (from is null)
        {
            return [outerRow is null
                ? new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, object>(outerRow, StringComparer.OrdinalIgnoreCase)];
        }

        // AUTO-ROWID: keep the hidden storage columns in the row when the statement asks for one, so the same
        // rows serve the SELECT list of a join as well as a single-table projection.
        bool includeHidden = ReadsHiddenColumns || columns.Any(c =>
            c.Name.Contains(Constants.PersistenceConstants.InternalRowIdColumnName, StringComparison.OrdinalIgnoreCase) ||
            c.Name.Contains(Constants.PersistenceConstants.VirtualRowIdColumnName, StringComparison.OrdinalIgnoreCase));

        List<Dictionary<string, object>> result;
        string leftAliasForTemplate;
        string leftNameForTemplate;
        IReadOnlyList<string>? leftDeclaredColumns;
        ITable? leftTable = null;

        if (from.CompoundSubquery is not null)
        {
            // A set operation as the source (a subquery that is one): its combined rows, under the first arm's names.
            var rows = RenameDerivedColumns(ExecuteSetOperation(from.CompoundSubquery, outerRow), from.ColumnAliases);
            var alias = string.IsNullOrWhiteSpace(from.Alias) ? null : from.Alias;
            result = alias is null ? rows : QualifyDerivedRows(rows, alias);
            leftAliasForTemplate = alias ?? string.Empty;
            leftNameForTemplate = leftAliasForTemplate;
            if (from.ColumnAliases.Count > 0)
            {
                leftDeclaredColumns = [.. from.ColumnAliases];
            }
            else
            {
                leftDeclaredColumns = result.Count > 0 ? [.. result[0].Keys] : [];
            }
        }
        else if (from.WithSubquery is not null)
        {
            // A WITH clause inside a derived table: its CTEs are in scope for its own query (shadowing an enclosing CTE
            // of the same name only within it) and its outer query gives the rows.
            var rows = RenameDerivedColumns(ExecuteWithSubquery(from.WithSubquery, outerRow), from.ColumnAliases);
            var alias = string.IsNullOrWhiteSpace(from.Alias) ? null : from.Alias;
            result = alias is null ? rows : QualifyDerivedRows(rows, alias);
            leftAliasForTemplate = alias ?? string.Empty;
            leftNameForTemplate = leftAliasForTemplate;
            if (from.ColumnAliases.Count > 0)
            {
                leftDeclaredColumns = [.. from.ColumnAliases];
            }
            else if (rows.Count > 0)
            {
                leftDeclaredColumns = [.. rows[0].Keys.Where(static key => !key.Contains('.', StringComparison.Ordinal))];
            }
            else
            {
                leftDeclaredColumns = [];
            }
        }
        else if (from.ValuesSubquery is not null)
        {
            var rows = RenameDerivedColumns(ExecuteValues(from.ValuesSubquery, outerRow), from.ColumnAliases);
            var alias = string.IsNullOrWhiteSpace(from.Alias) ? null : from.Alias;
            result = alias is null ? rows : QualifyDerivedRows(rows, alias);
            leftAliasForTemplate = alias ?? string.Empty;
            leftNameForTemplate = leftAliasForTemplate;
            leftDeclaredColumns = AstExecutor.ValuesColumnNames(from.ValuesSubquery, from.ColumnAliases);
        }
        else if (from.Subquery is not null)
        {
            var rows = RenameDerivedColumns(ExecuteSelect(from.Subquery, outerRow), from.ColumnAliases);
            var alias = string.IsNullOrWhiteSpace(from.Alias) ? null : from.Alias;

            // A derived table re-qualifies its own output with its alias, so a qualified reference is an exact key.
            result = alias is null ? rows : QualifyDerivedRows(rows, alias);

            // The JOINs below are executed for a derived FROM too. This branch used to return here, which dropped the join:
            // `FROM (SELECT …) c0 LEFT JOIN t v` answered with the derived columns only and `v.*` resolved to nothing.
            leftAliasForTemplate = alias ?? string.Empty;
            leftNameForTemplate = leftAliasForTemplate;
            leftDeclaredColumns = from.ColumnAliases.Count > 0
                ? [.. from.ColumnAliases]
                : [.. from.Subquery.Columns.Select(static c => c.Alias ?? c.Name)];
        }
        else if (from.JsonTableFunction is not null)
        {
            // Issue #956: json_each/json_tree as the query's source; issue #1029 adds SQL Server's OPENJSON. The rows are
            // read from the document the arguments evaluate to, in the enclosing row's scope, so a correlated subquery
            // reads the outer row's column.
            var alias = JsonTableSourceAlias(from);
            result = QualifyDerivedRows(JsonTableRows(from, outerRow), alias);
            leftAliasForTemplate = alias;
            leftNameForTemplate = from.TableName;
            leftDeclaredColumns = from.JsonTableColumnNames;
        }
        else if (_commonTables.TryGetValue(from.TableName, out var commonTable))
        {
            // A common table expression of the statement's WITH clause, read before a table of the same name.
            var cteAlias = string.IsNullOrWhiteSpace(from.Alias) ? from.TableName : from.Alias;
            result = commonTable.Rows.ConvertAll(row => QualifyRow(row, cteAlias, from.TableName));
            leftAliasForTemplate = cteAlias;
            leftNameForTemplate = from.TableName;
            leftDeclaredColumns = commonTable.Columns;
        }
        else
        {
            if (!_tables.TryGetValue(from.TableName, out var table))
            {
                throw new InvalidOperationException(SqlErrors.NoSuchTable(from.TableName));
            }

            // ✅ AUTO-ROWID: Use SelectIncludingRowId when a hidden storage column is explicitly requested
            var tableRows = ReadTableRows(from.TableName, table, includeHidden);

            var tableAlias = string.IsNullOrWhiteSpace(from.Alias) ? from.TableName : from.Alias;

            result = QualifiedTableRows(tableRows, tableAlias, from.TableName, cacheable: !includeHidden);
            leftAliasForTemplate = tableAlias;
            leftNameForTemplate = from.TableName;
            leftTable = table;

            // Read only when a RIGHT join actually needs placeholders: a strict ITable mock in a unit test need not wire
            // `Columns` for a query that never samples an empty side.
            leftDeclaredColumns = null;
        }

        // The sources merged into the left side so far, each with the columns it declares: the input of a NATURAL or
        // USING join, which matches columns by name across these sources and the right one. Built only when the query
        // has such a join: a strict ITable mock in a unit test need not wire `Columns` for a query that never reads it.
        bool needsJoinColumns = from.Joins.Exists(static join => join.IsNatural || join.UsingColumns.Count > 0);
        List<(string Alias, IReadOnlyList<string> Columns)>? joinedSources = null;
        if (needsJoinColumns)
        {
            IReadOnlyList<string> leftSourceColumns;
            if (leftDeclaredColumns is not null)
            {
                leftSourceColumns = leftDeclaredColumns;
            }
            else if (leftTable is not null)
            {
                leftSourceColumns = leftTable.Columns;
            }
            else if (result.Count > 0)
            {
                leftSourceColumns = [.. result[0].Keys.Where(static key => !key.Contains('.', StringComparison.Ordinal))];
            }
            else
            {
                leftSourceColumns = [];
            }

            joinedSources = [(leftAliasForTemplate, leftSourceColumns)];
        }

        // Process JOINs parsed by EnhancedSqlParser
        foreach (var join in from.Joins)
        {
            if (join.IsLateral)
            {
                var lateralAlias = string.IsNullOrWhiteSpace(join.Table.Alias) ? join.Table.TableName : join.Table.Alias;
                result = ExecuteLateralJoin(result, join, outerRow);
                joinedSources?.Add((lateralAlias, LateralColumns(join.Table)));
                continue;
            }

            if (join.Table.JsonTableFunction is not null)
            {
                // Issue #956: a table-valued JSON function on the right of a join is evaluated for each left row, as
                // SQLite evaluates a table-valued function's arguments per row: json_each(t.tags) reads the tags of the
                // row it is joined to.
                result = ExecuteJsonTableJoin(result, join, outerRow);
                joinedSources?.Add((JsonTableSourceAlias(join.Table), join.Table.JsonTableColumnNames));
                continue;
            }

            var rightSource = ResolveJoinRightSource(join.Table, outerRow, needsJoinColumns, includeHidden);
            var rightRows = rightSource.Rows;
            var rightAlias = rightSource.Alias;
            var rightNullTemplate = rightSource.NullTemplate;
            var rightColumns = rightSource.Columns;

            // NATURAL and USING joins carry no ON expression: their condition is the equality of every resolved column
            // pair (SQLite's rule); a NATURAL join with no common column pairs every row, like a cross join.
            var onCondition = join.OnCondition;
            if (join.IsNatural || join.UsingColumns.Count > 0)
            {
                onCondition = BuildJoinEqualityCondition(
                    JoinColumns.Resolve(join.IsNatural, join.UsingColumns, joinedSources!, rightColumns!),
                    rightAlias);
            }

            var enclosingJoinRow = _joinOuterRow;
            var enclosingJoinNames = _joinInnerNames;
            _joinOuterRow = outerRow;
            _joinInnerNames = outerRow is null ? null : VisibleSourceNames(from);
            try
            {
                result = join.Type switch
                {
                    JoinNode.JoinType.Inner or JoinNode.JoinType.Cross => ExecuteInnerJoin(result, rightRows, onCondition),
                    JoinNode.JoinType.Left => ExecuteLeftJoin(result, rightRows, onCondition, rightNullTemplate),
                    JoinNode.JoinType.Right => ExecuteLeftJoin(
                        rightRows,
                        result,
                        onCondition,
                        BuildNullTemplateFor(result, leftAliasForTemplate, leftNameForTemplate, leftDeclaredColumns ?? leftTable?.Columns)),
                    JoinNode.JoinType.Full => ExecuteFullJoin(result, rightRows, onCondition),
                    _ => ExecuteInnerJoin(result, rightRows, onCondition),
                };
            }
            finally
            {
                _joinOuterRow = enclosingJoinRow;
                _joinInnerNames = enclosingJoinNames;
            }

            joinedSources?.Add((rightAlias, rightColumns!));
        }

        return result;
    }

    /// <summary>One source on the right side of a JOIN: its rows, outer-join NULL template, columns and alias.</summary>
    /// <param name="Rows">The source's rows, qualified with its alias when it has one.</param>
    /// <param name="NullTemplate">The NULL template used for unmatched outer-join rows when the source has no rows.</param>
    /// <param name="Columns">The declared columns when a NATURAL/USING join needs them, otherwise <see langword="null"/>.</param>
    /// <param name="Alias">The source's alias (its name for a table, or the derived table's alias).</param>
    private readonly record struct JoinRightSource(
        List<Dictionary<string, object>> Rows,
        Dictionary<string, object> NullTemplate,
        IReadOnlyList<string>? Columns,
        string Alias);

    /// <summary>
    /// A table-valued JSON function source's rows, for one row context: SQLite's <c>json_each</c>/<c>json_tree</c>
    /// (issue #956), read by <see cref="JsonTableFunctions.Rows"/>, SQL Server's <c>OPENJSON</c> (issue #1029), read
    /// by <see cref="TsqlOpenJson.Rows"/>, and the ANSI <c>JSON_TABLE</c> (issue #958), read by
    /// <see cref="JsonAnsiTableFunctions.Rows"/> — each from the document the arguments evaluate to.
    /// </summary>
    /// <param name="source">The source, carrying the function name, its argument expressions and its columns.</param>
    /// <param name="context">The row the arguments are evaluated in: the enclosing row of a correlated subquery, or the
    /// left row of a join.</param>
    /// <returns>The rows, each with the source's columns.</returns>
    /// <exception cref="InvalidOperationException">
    /// <c>OPENJSON</c> outside the T-SQL profile is an unknown function, as it is in SQLite and PostgreSQL.
    /// </exception>
    private List<Dictionary<string, object>> JsonTableRows(FromNode source, Dictionary<string, object>? context)
    {
        var arguments = source.JsonTableArguments;
        if (arguments.Count is 0 or > 2)
        {
            throw new InvalidOperationException(
                $"wrong number of arguments to function {source.JsonTableFunction}()");
        }

        if (TsqlOpenJson.IsTableFunction(source.JsonTableFunction) && !SqlScalarExpression.IsTSqlProfileActive)
        {
            // Issue #1029: only the T-SQL profile routes OPENJSON; Native and PostgreSQL have no such function.
            throw SqlFunctionNames.NoSuchFunction(source.JsonTableFunction!);
        }

        var row = context ?? new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        object? document = EvaluateExpression(arguments[0], row);
        object? path = arguments.Count > 1 ? EvaluateExpression(arguments[1], row) : null;
        return TsqlOpenJson.IsTableFunction(source.JsonTableFunction)
            ? TsqlOpenJson.Rows(document, path, source.OpenJsonColumns)
            : JsonAnsiTableFunctions.IsTableFunction(source.JsonTableFunction)
                ? JsonAnsiTableFunctions.Rows(document, path, source.JsonTableColumns, source.JsonTableOnError)
                : JsonTableFunctions.Rows(source.JsonTableFunction!, document, path);
    }

    /// <summary>
    /// The name a table-valued JSON function source's columns are keyed by: its alias, or the function's own name
    /// (SQLite lets a reference be qualified by either).
    /// </summary>
    /// <param name="source">The source.</param>
    /// <returns>The alias.</returns>
    private static string JsonTableSourceAlias(FromNode source) =>
        string.IsNullOrWhiteSpace(source.Alias) ? source.TableName : source.Alias;

    /// <summary>
    /// Executes a JOIN whose right source is a table-valued JSON function (issue #956): the function's rows are read for
    /// each left row, so its argument may name a column of the left side (<c>FROM t JOIN json_each(t.tags) j</c>), then
    /// merged, ON-filtered and (for LEFT) null-extended as any other join.
    /// </summary>
    /// <param name="left">The rows of the sources so far.</param>
    /// <param name="join">The join, whose right source is the JSON function.</param>
    /// <param name="outerRow">The enclosing row of a correlated subquery.</param>
    /// <returns>The joined rows.</returns>
    private List<Dictionary<string, object>> ExecuteJsonTableJoin(
        List<Dictionary<string, object>> left, JoinNode join, Dictionary<string, object>? outerRow)
    {
        var alias = JsonTableSourceAlias(join.Table);
        var output = new List<Dictionary<string, object>>();
        foreach (var leftRow in left)
        {
            var context = outerRow is null ? leftRow : MergeRows(outerRow, leftRow);
            var rows = QualifyDerivedRows(JsonTableRows(join.Table, context), alias);
            bool matched = false;
            foreach (var rightRow in rows)
            {
                var merged = MergeRows(leftRow, rightRow);
                if (join.OnCondition is null || EvaluateJoinCondition(join.OnCondition, merged))
                {
                    output.Add(merged);
                    matched = true;
                }
            }

            if (!matched && join.Type is JoinNode.JoinType.Left)
            {
                var template = BuildNullTemplateFor([], alias, alias, [.. join.Table.JsonTableColumnNames]);
                output.Add(MergeRows(
                    leftRow,
                    template.ToDictionary(static kv => kv.Key, static _ => (object)DBNull.Value)));
            }
        }

        return output;
    }

    /// <summary>
    /// Resolves one JOIN right-hand source: a table, a common table expression or a derived table
    /// (<c>JOIN (SELECT …) AS d</c>).
    /// </summary>
    /// <param name="source">The right-hand table reference.</param>
    /// <param name="outerRow">The enclosing row, for a correlated subquery.</param>
    /// <param name="includeColumns">Whether the declared columns are needed for a NATURAL/USING join.</param>
    /// <param name="includeHidden">Whether the hidden rowid storage columns must be present in the rows.</param>
    /// <returns>The resolved source.</returns>
    private JoinRightSource ResolveJoinRightSource(
        FromNode source,
        Dictionary<string, object>? outerRow,
        bool includeColumns,
        bool includeHidden = false)
    {
        if (source.Subquery is not null)
        {
            var rows = RenameDerivedColumns(ExecuteSelect(source.Subquery, outerRow), source.ColumnAliases);
            return BuildDerivedJoinSource(source.Alias, rows, DeclaredDerivedColumns(source), includeColumns);
        }

        if (source.ValuesSubquery is not null)
        {
            var rows = RenameDerivedColumns(ExecuteValues(source.ValuesSubquery, outerRow), source.ColumnAliases);
            return BuildDerivedJoinSource(
                source.Alias, rows, AstExecutor.ValuesColumnNames(source.ValuesSubquery, source.ColumnAliases), includeColumns);
        }

        if (source.WithSubquery is not null)
        {
            var rows = RenameDerivedColumns(ExecuteWithSubquery(source.WithSubquery, outerRow), source.ColumnAliases);
            return BuildDerivedJoinSource(source.Alias, rows, DeclaredDerivedColumns(source), includeColumns);
        }

        if (source.CompoundSubquery is not null)
        {
            var rows = RenameDerivedColumns(ExecuteSetOperation(source.CompoundSubquery, outerRow), source.ColumnAliases);
            return BuildDerivedJoinSource(source.Alias, rows, DeclaredDerivedColumns(source), includeColumns);
        }

        var tableName = source.TableName;
        var alias = string.IsNullOrWhiteSpace(source.Alias) ? tableName : source.Alias;
        if (_commonTables.TryGetValue(tableName, out var commonTable))
        {
            var rows = commonTable.Rows.ConvertAll(r => QualifyRow(r, alias, tableName));
            return new JoinRightSource(
                rows,
                BuildNullTemplateFor([], alias, tableName, commonTable.Columns),
                includeColumns ? commonTable.Columns : null,
                alias);
        }

        if (!_tables.TryGetValue(tableName, out var table))
            throw new InvalidOperationException(SqlErrors.NoSuchTable(tableName));

        return new JoinRightSource(
            QualifiedTableRows(ReadTableRows(tableName, table, includeHidden), alias, tableName, cacheable: !includeHidden),
            BuildQualifiedNullTemplate(table, alias, tableName),
            includeColumns ? table.Columns : null,
            alias);
    }

    /// <summary>Qualifies a derived join source with its alias and builds its NULL template and column list.</summary>
    /// <param name="aliasText">The derived table's alias, when it has one.</param>
    /// <param name="rows">The derived table's rows.</param>
    /// <param name="declaredColumns">Its declared output columns, or empty when not known.</param>
    /// <param name="includeColumns">Whether the column list is needed for a NATURAL/USING join.</param>
    /// <returns>The resolved source.</returns>
    private static JoinRightSource BuildDerivedJoinSource(
        string? aliasText,
        List<Dictionary<string, object>> rows,
        List<string> declaredColumns,
        bool includeColumns)
    {
        var alias = string.IsNullOrWhiteSpace(aliasText) ? null : aliasText;
        var qualified = alias is null ? rows : QualifyDerivedRows(rows, alias);
        List<string> columns = declaredColumns;
        if (columns.Count == 0 && qualified.Count > 0)
        {
            columns = [.. qualified[0].Keys.Where(static key => !key.Contains('.', StringComparison.Ordinal))];
        }

        var template = BuildNullTemplateFor(qualified, alias ?? string.Empty, alias ?? string.Empty, columns);
        return new JoinRightSource(qualified, template, includeColumns ? columns : null, alias ?? string.Empty);
    }

    /// <summary>Renames a derived table's rows by position to its <c>AS t(x, y)</c> column aliases.</summary>
    private static List<Dictionary<string, object>> RenameDerivedColumns(
        List<Dictionary<string, object>> rows, IReadOnlyList<string> aliases)
    {
        if (aliases.Count == 0)
        {
            return rows;
        }

        return [.. rows.Select(row =>
        {
            var renamed = new Dictionary<string, object>(aliases.Count, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < aliases.Count; i++)
            {
                renamed[aliases[i]] = i < row.Count ? row.ElementAt(i).Value : DBNull.Value;
            }

            return renamed;
        })];
    }

    /// <summary>The declared output columns of a derived table: alias list, VALUES names, or the subquery's select list.</summary>
    private static List<string> DeclaredDerivedColumns(FromNode source)
    {
        if (source.ColumnAliases.Count > 0)
        {
            return [.. source.ColumnAliases];
        }

        if (source.ValuesSubquery is { } values)
        {
            return AstExecutor.ValuesColumnNames(values, null);
        }

        if (source.Subquery is { } subquery && !subquery.Columns.Exists(static c => c.IsWildcard))
        {
            return subquery.Columns.ConvertAll(static c => c.Alias ?? c.Name);
        }

        return [];
    }

    /// <summary>The columns a <c>LATERAL</c> right source declares, for a following NATURAL/USING join.</summary>
    private static IReadOnlyList<string> LateralColumns(FromNode source) => DeclaredDerivedColumns(source);

    /// <summary>
    /// Executes a <c>LATERAL</c> join: the right-hand subquery/values source is evaluated per left row with that row
    /// as its outer row, then merged, ON-filtered and (for LEFT) null-extended like a normal join.
    /// </summary>
    private List<Dictionary<string, object>> ExecuteLateralJoin(
        List<Dictionary<string, object>> left, JoinNode join, Dictionary<string, object>? outerRow)
    {
        var source = join.Table;
        var alias = string.IsNullOrWhiteSpace(source.Alias) ? source.TableName : source.Alias;
        var output = new List<Dictionary<string, object>>();
        foreach (var leftRow in left)
        {
            var context = outerRow is null ? leftRow : MergeRows(outerRow, leftRow);
            var (rightRows, declared) = ResolveLateralRows(source, context);
            var qualified = alias.Length > 0 ? QualifyDerivedRows(rightRows, alias) : rightRows;
            bool matched = false;
            foreach (var rightRow in qualified)
            {
                var merged = MergeRows(leftRow, rightRow);
                if (join.OnCondition is null || EvaluateCondition(join.OnCondition, merged))
                {
                    output.Add(merged);
                    matched = true;
                }
            }

            if (!matched && join.Type is JoinNode.JoinType.Left)
            {
                var template = BuildNullTemplateFor([], alias, alias, declared);
                output.Add(MergeRows(leftRow, template.ToDictionary(static kv => kv.Key, static _ => (object)DBNull.Value)));
            }
        }

        return output;
    }

    private (List<Dictionary<string, object>> Rows, IReadOnlyList<string> Declared) ResolveLateralRows(
        FromNode source, Dictionary<string, object> context)
    {
        if (source.JsonTableFunction is not null)
        {
            // Issue #956: a LATERAL json_each/json_tree source is read for each left row, as its arguments are; issue
            // #1029 routes OPENJSON the same way.
            var alias = JsonTableSourceAlias(source);
            return (QualifyDerivedRows(JsonTableRows(source, context), alias), source.JsonTableColumnNames);
        }

        if (source.Subquery is not null)
        {
            return (RenameDerivedColumns(ExecuteSelect(source.Subquery, context), source.ColumnAliases),
                DeclaredDerivedColumns(source));
        }

        if (source.ValuesSubquery is not null)
        {
            return (RenameDerivedColumns(ExecuteValues(source.ValuesSubquery, context), source.ColumnAliases),
                AstExecutor.ValuesColumnNames(source.ValuesSubquery, source.ColumnAliases));
        }

        if (source.WithSubquery is not null)
        {
            return (RenameDerivedColumns(ExecuteWithSubquery(source.WithSubquery, context), source.ColumnAliases),
                DeclaredDerivedColumns(source));
        }

        if (source.CompoundSubquery is not null)
        {
            return (RenameDerivedColumns(ExecuteSetOperation(source.CompoundSubquery, context), source.ColumnAliases),
                DeclaredDerivedColumns(source));
        }

        return ([], []);
    }

    /// <summary>
    /// The condition of a NATURAL or USING join: an equality between each resolved column pair, combined with AND.
    /// </summary>
    /// <param name="pairs">The resolved column pairs.</param>
    /// <param name="rightAlias">The right source's alias.</param>
    /// <returns>The condition, or <see langword="null"/> when <paramref name="pairs"/> is empty (a cross join).</returns>
    private static ExpressionNode? BuildJoinEqualityCondition(List<JoinColumns.Pair> pairs, string rightAlias)
    {
        ExpressionNode? condition = null;
        foreach (var pair in pairs)
        {
            var equality = new BinaryExpressionNode
            {
                Left = new ColumnReferenceNode
                {
                    TableAlias = string.IsNullOrEmpty(pair.LeftAlias) ? null : pair.LeftAlias,
                    ColumnName = pair.LeftColumn,
                },
                Operator = "=",
                Right = new ColumnReferenceNode { TableAlias = rightAlias, ColumnName = pair.RightColumn },
            };
            condition = condition is null
                ? equality
                : new BinaryExpressionNode { Left = condition, Operator = "AND", Right = equality };
        }

        return condition;
    }

    /// <summary>A derived table re-qualifies its own output with its alias, so a qualified reference is an exact key.</summary>
    /// <param name="rows">The derived table's rows.</param>
    /// <param name="alias">The derived table's alias.</param>
    /// <returns>The rows carrying <c>alias.column</c> and the bare <c>column</c> for each column.</returns>
    private static List<Dictionary<string, object>> QualifyDerivedRows(List<Dictionary<string, object>> rows, string alias) =>
        [.. rows.Select(row =>
        {
            var qualified = new Dictionary<string, object>(row.Count * 2, StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in row)
            {
                var dot = key.LastIndexOf('.');
                var bare = dot >= 0 && dot < key.Length - 1 ? key[(dot + 1)..] : key;
                bare = bare.Trim('`', '"', '[', ']');
                qualified[$"{alias}.{bare}"] = value;
                qualified[bare] = value;
            }

            return qualified;
        })];

    /// <summary>
    /// The enclosing row of the correlated subquery whose joins are being executed, and the names its own sources make
    /// visible: an ON condition reads the outer columns as WHERE does (<see cref="FilterByWhere"/>), so
    /// <c>(SELECT … FROM t JOIN u ON u.k = outer.k)</c> joined on the outer row instead of failing.
    /// </summary>
    private Dictionary<string, object>? _joinOuterRow;
    private HashSet<string>? _joinInnerNames;

    private bool EvaluateJoinCondition(ExpressionNode condition, Dictionary<string, object> merged)
    {
        if (_joinOuterRow is not { } outerRow)
        {
            return EvaluateCondition(condition, merged);
        }

        var evaluationRow = new Dictionary<string, object>(merged, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in outerRow)
        {
            int dot = key.LastIndexOf('.');
            if (!evaluationRow.ContainsKey(key) || (dot > 0 && _joinInnerNames?.Contains(key[..dot]) == false))
            {
                evaluationRow[key] = value;
            }
        }

        return EvaluateCondition(condition, evaluationRow);
    }

    private List<Dictionary<string, object>> ExecuteInnerJoin(
        List<Dictionary<string, object>> left,
        List<Dictionary<string, object>> right,
        ExpressionNode? onCondition)
    {
        var output = new List<Dictionary<string, object>>();
        var candidates = JoinCandidates(left, right, onCondition);
        foreach (var leftRow in left)
        {
            foreach (var rightRow in RowsAt(right, candidates(leftRow)))
            {
                var merged = MergeRows(leftRow, rightRow);
                if (onCondition is null || EvaluateJoinCondition(onCondition, merged))
                    output.Add(merged);
            }
        }
        return output;
    }

    private List<Dictionary<string, object>> ExecuteLeftJoin(
        List<Dictionary<string, object>> left,
        List<Dictionary<string, object>> right,
        ExpressionNode? onCondition,
        Dictionary<string, object>? rightNullTemplate = null)
    {
        var output = new List<Dictionary<string, object>>();
        var candidates = JoinCandidates(left, right, onCondition);
        foreach (var leftRow in left)
        {
            bool matched = false;
            foreach (var rightRow in RowsAt(right, candidates(leftRow)))
            {
                var merged = MergeRows(leftRow, rightRow);
                if (onCondition is null || EvaluateJoinCondition(onCondition, merged))
                {
                    output.Add(merged);
                    matched = true;
                }
            }
            if (!matched)
            {
                // Add left row with NULLs for right side columns
                var nullRight = right.Count > 0
                    ? right[0].ToDictionary(kv => kv.Key, _ => (object)DBNull.Value)
                    : rightNullTemplate is not null
                        ? rightNullTemplate.ToDictionary(kv => kv.Key, _ => (object)DBNull.Value)
                        : [];
                output.Add(MergeRows(leftRow, nullRight));
            }
        }
        return output;
    }

    private List<Dictionary<string, object>> ExecuteFullJoin(
        List<Dictionary<string, object>> left,
        List<Dictionary<string, object>> right,
        ExpressionNode? onCondition)
    {
        var output = ExecuteLeftJoin(left, right, onCondition);
        // Add unmatched right rows
        foreach (var rightRow in right)
        {
            bool matched = left.Any(leftRow =>
            {
                var merged = MergeRows(leftRow, rightRow);
                return onCondition is null || EvaluateJoinCondition(onCondition, merged);
            });
            if (!matched)
            {
                var nullLeft = left.Count > 0
                    ? left[0].ToDictionary(kv => kv.Key, _ => (object)DBNull.Value)
                    : [];
                output.Add(MergeRows(nullLeft, rightRow));
            }
        }
        return output;
    }

    private static Dictionary<string, object> MergeRows(
        Dictionary<string, object> left,
        Dictionary<string, object> right)
    {
        var merged = new Dictionary<string, object>(left.Count + right.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in left) merged[k] = v;
        foreach (var (k, v) in right) if (!merged.ContainsKey(k)) merged[k] = v;
        return merged;
    }

    private static Dictionary<string, object> QualifyRow(Dictionary<string, object> row, string alias, string tableName)
    {
        var qualified = new Dictionary<string, object>(row.Count * 3, StringComparer.OrdinalIgnoreCase);

        foreach (var (key, value) in row)
        {
            qualified[key] = value;
            qualified[$"{alias}.{key}"] = value;
            qualified[$"{tableName}.{key}"] = value;
        }

        return qualified;
    }

    /// <summary>
    /// A NULL template for one side of an outer join, from its rows or — when it has none — from the columns it declares.
    /// </summary>
    /// <param name="rows">The side's rows (already qualified).</param>
    /// <param name="alias">The side's alias.</param>
    /// <param name="tableName">The side's table name (the alias itself for a derived table).</param>
    /// <param name="declaredColumns">The columns the side declares, used when it has no rows to sample.</param>
    /// <returns>A template whose keys are the bare, alias-qualified and table-qualified column names.</returns>
    private static Dictionary<string, object> BuildNullTemplateFor(
        IReadOnlyList<Dictionary<string, object>> rows,
        string alias,
        string tableName,
        IReadOnlyList<string>? declaredColumns)
    {
        var template = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        IEnumerable<string> columns = rows.Count > 0 ? rows[0].Keys : declaredColumns ?? [];

        foreach (var column in columns)
        {
            var dot = column.LastIndexOf('.');
            var bare = (dot >= 0 && dot < column.Length - 1 ? column[(dot + 1)..] : column).Trim('`', '"', '[', ']');

            template[bare] = DBNull.Value;
            if (alias.Length > 0)
            {
                template[$"{alias}.{bare}"] = DBNull.Value;
            }

            if (tableName.Length > 0)
            {
                template[$"{tableName}.{bare}"] = DBNull.Value;
            }
        }

        return template;
    }

    private static Dictionary<string, object> BuildQualifiedNullTemplate(ITable table, string alias, string tableName)
    {
        var template = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        foreach (var columnName in table.Columns)
        {
            template[columnName] = DBNull.Value;
            template[$"{alias}.{columnName}"] = DBNull.Value;
            template[$"{tableName}.{columnName}"] = DBNull.Value;
        }

        return template;
    }

    /// <summary>
    /// Applies a projection whose select list holds at least one aggregate function: groups the rows (<c>GROUP BY</c>, or
    /// one group when the statement has none) and produces one output row per group.
    /// </summary>
    /// <param name="sourceRows">The filtered source rows.</param>
    /// <param name="selectNode">The SELECT node, for its select list and GROUP BY.</param>
    /// <returns>The aggregated rows.</returns>
    private List<(Dictionary<string, object> Output, List<Dictionary<string, object>> Rows)> ApplyAggregateProjection(
        List<Dictionary<string, object>> sourceRows,
        SelectNode selectNode)
    {
        var groups = new List<(List<Dictionary<string, object>> Rows, List<int>? ActiveSet)>();
        if (selectNode.GroupBy?.Columns is { Count: > 0 } groupColumns)
        {
            if (selectNode.GroupBy.GroupingSets is { Count: > 0 } groupingSets)
            {
                foreach (var activeSet in groupingSets)
                {
                    var byKey = new Dictionary<string, List<Dictionary<string, object>>>(StringComparer.Ordinal);
                    foreach (var row in sourceRows)
                    {
                        var key = string.Join(
                            '\u0001',
                            groupColumns.Select((column, i) => activeSet.Contains(i)
                                ? "a:" + (Convert.ToString(GroupTermValue(selectNode, i, column, row), CultureInfo.InvariantCulture) ?? "\u0000")
                                : "i:"));
                        if (!byKey.TryGetValue(key, out var rows))
                        {
                            byKey[key] = rows = [];
                        }

                        rows.Add(row);
                    }

                    if (activeSet.Count == 0 && byKey.Count == 0)
                    {
                        // An empty grouping set is the grand total: one row even when no source row matched.
                        groups.Add(([], activeSet));
                    }
                    else
                    {
                        foreach (var rows in byKey.Values)
                        {
                            groups.Add((rows, activeSet));
                        }
                    }
                }
            }
            else
            {
                var byKey = new Dictionary<string, List<Dictionary<string, object>>>(StringComparer.Ordinal);
                foreach (var row in sourceRows)
                {
                    var key = string.Join(
                        '\u0001',
                        groupColumns.Select((column, i) => Convert.ToString(GroupTermValue(selectNode, i, column, row), CultureInfo.InvariantCulture) ?? "\u0000"));
                    if (!byKey.TryGetValue(key, out var rows))
                    {
                        byKey[key] = rows = [];
                    }

                    rows.Add(row);
                }

                foreach (var rows in byKey.Values)
                {
                    groups.Add((rows, null));
                }
            }
        }
        else
        {
            // SQLite answers `SELECT COUNT(*) … WHERE <nothing matches>` with one row holding 0, not with no rows.
            groups.Add((sourceRows, null));
        }

        // Plain columns are named as the plain projection names them: a bare name, qualified only when two columns share
        // it. An aggregate keeps its argument's name unless another column already has that name; then it takes SQLite's
        // text form. COUNT(c.id) beside a.id was named "id" and overwrote a.id, and MAX(v) overwrote MIN(v).
        var outputNameCounts = ProjectionKeyNameNormalizer.BuildDuplicateCounts(
            selectNode.Columns.Where(c => c.AggregateFunction is null && string.IsNullOrWhiteSpace(c.Alias)).Select(c => c.Name));
        var outputNames = new List<string>(selectNode.Columns.Count);
        var takenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in selectNode.Columns.Where(static c => c.AggregateFunction is null || c.Alias is not null))
        {
            takenNames.Add(AggregateOutputName(column, outputNameCounts));
        }

        // The same aggregate written again (COUNT(*), COUNT(*)) takes the first one's name with a :1, :2 suffix, the rule
        // every repeated column name follows.
        var firstAggregateNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in selectNode.Columns)
        {
            var name = AggregateOutputName(column, outputNameCounts);
            if (column.AggregateFunction is not null && column.Alias is null)
            {
                var text = AggregateText(column);
                if (firstAggregateNames.TryGetValue(text, out var first))
                {
                    name = AggregateSelectItem.NextFreeSuffix(first, takenNames);
                    takenNames.Add(name);
                }
                else
                {
                    if (!takenNames.Add(name))
                    {
                        name = text;
                        takenNames.Add(name);
                    }

                    firstAggregateNames[text] = name;
                }
            }

            outputNames.Add(name);
        }

        var projected = new List<(Dictionary<string, object> Output, List<Dictionary<string, object>> Rows)>(groups.Count);
        foreach (var (group, activeSet) in groups)
        {
            var previousQuery = _groupingSetQuery;
            var previousSet = _activeGroupingSet;
            _groupingSetQuery = activeSet is not null ? selectNode.GroupBy : null;
            _activeGroupingSet = activeSet;
            try
            {
                var output = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                var referenceRow = group.Count > 0 ? group[0] : null;
                for (int i = 0; i < selectNode.Columns.Count; i++)
                {
                    var column = selectNode.Columns[i];
                    if (column.IsWildcard)
                    {
                        // SELECT * … GROUP BY: one row per group, its values from one of the group's rows, as SQLite answers.
                        foreach (var (key, value) in referenceRow ?? [])
                        {
                            if (!Constants.PersistenceConstants.IsHiddenInternalColumnName(key))
                            {
                                ProjectionKeyNameNormalizer.AddColumn(output, key, value);
                            }
                        }

                        continue;
                    }

                    ProjectionKeyNameNormalizer.AddColumn(
                        output,
                        outputNames[i],
                        column.AggregateFunction is not null
                            ? EvaluateAggregate(column, group)
                            : EvaluateGroupExpression(column, group, referenceRow));
                }

                // HAVING keeps a group only when its condition is true. It was parsed and never applied, so every group came
                // back: HAVING n > 1 filtered nothing.
                if (selectNode.Having?.Condition is { } having && !HavingHolds(having, output, group))
                {
                    continue;
                }

                projected.Add((output, group));
            }
            finally
            {
                _groupingSetQuery = previousQuery;
                _activeGroupingSet = previousSet;
            }
        }

        // Window functions over the groups HAVING kept: SELECT aid, COUNT(*), RANK() OVER (ORDER BY COUNT(*) DESC).
        ApplyGroupWindowFunctions(projected, selectNode, outputNames);
        return projected;
    }

    /// <summary>
    /// Evaluates a HAVING condition for one group: an alias or an aggregate's output name reads the group's output, a
    /// column reads the group's first row, and an aggregate call (<c>COUNT(*)</c>, <c>SUM(a.id)</c>) is computed over
    /// the group's rows.
    /// </summary>
    private bool HavingHolds(ExpressionNode having, Dictionary<string, object> output, List<Dictionary<string, object>> group)
    {
        var previous = _aggregateGroup;
        _aggregateGroup = group;
        try
        {
            return EvaluateCondition(having, GroupLookup(output, group));
        }
        finally
        {
            _aggregateGroup = previous;
        }
    }

    /// <summary>
    /// The value of a non-aggregate select item for a group: its expression over the group's first row, with each aggregate
    /// call inside it (<c>CASE WHEN COUNT(*) > 1 …</c>, <c>SUM(CASE …)</c>) computed over the group's rows. Those calls
    /// were evaluated over the first row alone, so the CASE took its ELSE and MAX(v) inside it was NULL. A group with no
    /// row (an aggregate over no match) still answers its aggregates.
    /// </summary>
    private object? EvaluateGroupExpression(ColumnNode column, List<Dictionary<string, object>> group, Dictionary<string, object>? referenceRow)
    {
        var expression = column.Expression ?? new ColumnReferenceNode { TableAlias = column.TableAlias, ColumnName = column.Name };
        if (!ContainsAggregateCall(expression))
        {
            if (_groupingSetQuery is { } groupingQuery && _activeGroupingSet is { } activeSet && column.Expression is null)
            {
                int termIndex = GroupingTermIndex(groupingQuery, new ColumnReferenceNode { TableAlias = column.TableAlias, ColumnName = column.Name });
                if (termIndex >= 0 && !activeSet.Contains(termIndex))
                {
                    return null;
                }
            }

            return referenceRow is null ? null : EvaluateExpression(expression, referenceRow);
        }

        return WithAggregateGroup(group, () => EvaluateExpression(expression, referenceRow ?? new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)));
    }

    /// <summary>The GROUP BY term index of <paramref name="column"/>, or -1 when no term names it.</summary>
    private static int GroupingTermIndex(GroupByNode groupBy, ColumnReferenceNode column)
    {
        for (int i = 0; i < groupBy.Columns.Count; i++)
        {
            var term = groupBy.Columns[i];
            if (!string.Equals(term.ColumnName, column.ColumnName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(column.TableAlias) && !string.IsNullOrEmpty(term.TableAlias) &&
                !string.Equals(term.TableAlias, column.TableAlias, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return i;
        }

        return -1;
    }

    /// <summary>
    /// <c>GROUPING(term, …)</c> over the active grouping set: 1 when a term is not grouped in it (its output is NULL) and
    /// 0 when it is; several arguments make a bitmask with the rightmost argument as the low bit.
    /// </summary>
    private object EvaluateGroupingFunction(FunctionCallNode func)
    {
        if (_groupingSetQuery is not { } groupBy || _activeGroupingSet is not { } activeSet)
        {
            return 0L;
        }

        long mask = 0;
        foreach (var argument in func.Arguments)
        {
            bool grouped = false;
            if (argument is ColumnReferenceNode column)
            {
                int index = GroupingTermIndex(groupBy, column);
                grouped = index >= 0 && activeSet.Contains(index);
            }

            mask = (mask << 1) | (grouped ? 0L : 1L);
        }

        return mask;
    }

    /// <summary>
    /// A row's value for the GROUP BY term at <paramref name="index"/>: a position (<c>GROUP BY 1</c>) is that select
    /// item's value, an expression its value, a select-list alias of an expression (a subquery, a CASE) that item's
    /// expression — <c>CASE … END AS s … GROUP BY s</c> read a column s that no row has, so every row fell into one group
    /// — and anything else the column's.
    /// </summary>
    private object? GroupTermValue(SelectNode selectNode, int index, ColumnReferenceNode column, Dictionary<string, object> row)
    {
        var groupBy = selectNode.GroupBy!;
        var expression = index < groupBy.Expressions.Count ? groupBy.Expressions[index] : null;
        if (GroupTermPosition(expression, column) is { } position && position >= 1 && position <= selectNode.Columns.Count &&
            selectNode.Columns[position - 1] is { IsWildcard: false, AggregateFunction: null } item)
        {
            return EvaluateExpression(
                item.Expression ?? new ColumnReferenceNode { TableAlias = item.TableAlias, ColumnName = item.Name },
                row);
        }

        if (expression is not null)
        {
            return EvaluateExpression(expression, row);
        }

        if (string.IsNullOrWhiteSpace(column.TableAlias) && !SqlParser.RowHasKey(row, column.ColumnName) &&
            selectNode.Columns.Find(c => c.Expression is not null &&
                                         string.Equals(c.Alias, column.ColumnName, StringComparison.OrdinalIgnoreCase)) is { } aliased)
        {
            return EvaluateExpression(aliased.Expression!, row);
        }

        return GetValue(row, column);
    }

    /// <summary>The select-list position a GROUP BY term names (<c>GROUP BY 1</c>), or null.</summary>
    private static int? GroupTermPosition(ExpressionNode? expression, ColumnReferenceNode column)
    {
        var text = expression switch
        {
            LiteralNode { Value: int or long } literal => Convert.ToString(literal.Value, CultureInfo.InvariantCulture),
            null when string.IsNullOrEmpty(column.TableAlias) => column.ColumnName,
            _ => null,
        };

        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var position) ? position : null;
    }

    /// <summary>Evaluates <paramref name="evaluate"/> with the aggregate calls it meets computed over <paramref name="group"/>.</summary>
    private object? WithAggregateGroup(List<Dictionary<string, object>> group, Func<object?> evaluate)
    {
        var previous = _aggregateGroup;
        _aggregateGroup = group;
        try
        {
            return evaluate();
        }
        finally
        {
            _aggregateGroup = previous;
        }
    }

    /// <summary>Whether a select item aggregates: an aggregate column, or an expression with an aggregate call in it.</summary>
    private static bool IsAggregateItem(ColumnNode column) =>
        column.AggregateFunction is not null || (column.Expression is { } expression && ContainsAggregateCall(expression));

    /// <summary>
    /// Whether <paramref name="expression"/> calls an aggregate outside any subquery: such an expression is computed per
    /// group, not per row.
    /// </summary>
    private static bool ContainsAggregateCall(ExpressionNode expression) =>
        (expression is FunctionCallNode func && IsAggregateCall(func)) || ChildExpressions(expression).Any(ContainsAggregateCall);

    /// <summary>The operands of an expression, outside any subquery.</summary>
    private static IEnumerable<ExpressionNode> ChildExpressions(ExpressionNode expression)
    {
        IEnumerable<ExpressionNode?> children = expression switch
        {
            FunctionCallNode func => func.Arguments,
            BinaryExpressionNode binary => [binary.Left, binary.Right],
            CaseExpressionNode caseExpression =>
                [caseExpression.Operand, .. caseExpression.Whens.SelectMany(static w => new[] { w.Condition, w.Result }), caseExpression.Else],
            InExpressionNode inExpression => [inExpression.Expression, .. inExpression.Values],
            _ => [],
        };

        return children.OfType<ExpressionNode>();
    }

    /// <summary>A group's output over its first source row: the names a HAVING or ORDER BY key of a group can read.</summary>
    private static Dictionary<string, object> GroupLookup(Dictionary<string, object> output, List<Dictionary<string, object>> group)
    {
        var lookup = group.Count > 0
            ? new Dictionary<string, object>(group[0], StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in output)
        {
            lookup[key] = value;
        }

        return lookup;
    }

    private static readonly Regex AggregateCallTextRegex = new(
        @"^\s*(COUNT|SUM|AVG|MIN|MAX|TOTAL|GROUP_CONCAT|STRING_AGG|LISTAGG|JSON_GROUP_ARRAY)\s*\(\s*(DISTINCT\s+)?(?:(\*)|(?:([A-Za-z_]\w*)\.)?([A-Za-z_]\w*))\s*\)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// Reads <paramref name="text"/> as an aggregate call over a column or <c>*</c> (<c>COUNT(*)</c>,
    /// <c>SUM(DISTINCT a.id)</c>), the form an ORDER BY key of a grouped SELECT takes.
    /// </summary>
    internal static bool TryReadAggregateCall(string text, out ColumnNode column)
    {
        var match = AggregateCallTextRegex.Match(text);
        if (!match.Success)
        {
            column = new ColumnNode();
            return false;
        }

        column = new ColumnNode
        {
            AggregateFunction = match.Groups[1].Value.ToUpperInvariant(),
            AggregateDistinct = match.Groups[2].Success,
            TableAlias = match.Groups[4].Success ? match.Groups[4].Value : null,
            Name = match.Groups[3].Success ? "*" : match.Groups[5].Value,
        };
        return true;
    }

    /// <summary>
    /// The output name of a column of an aggregating SELECT, before a clash between aggregates is resolved. An
    /// unaliased aggregate or expression is named by its source text as written, matching SQLite (#1177).
    /// </summary>
    private static string AggregateOutputName(ColumnNode column, IReadOnlyDictionary<string, int> outputNameCounts) =>
        column.AggregateFunction is null
            ? ProjectionKeyNameNormalizer.ResolveOutputName(column.Name, column.TableAlias, column.Alias, outputNameCounts)
            : column.Alias ?? AggregateText(column);

    /// <summary>An aggregate column as SQLite names it without an alias: <c>COUNT(*)</c>, <c>SUM(n)</c>, <c>MAX(v)</c>.</summary>
    private static string AggregateText(ColumnNode column)
    {
        if (!string.IsNullOrWhiteSpace(column.SourceText))
        {
            return column.SourceText;
        }

        string argument;
        if (column.Name.Length == 0 || column.Name == "*")
        {
            argument = "*";
        }
        else if (string.IsNullOrWhiteSpace(column.TableAlias))
        {
            argument = column.Name;
        }
        else
        {
            argument = $"{column.TableAlias}.{column.Name}";
        }

        if (column.AggregateDistinct)
        {
            argument = "DISTINCT " + argument;
        }

        if (!string.IsNullOrEmpty(column.AggregateSecondColumn))
        {
            var second = string.IsNullOrWhiteSpace(column.AggregateSecondTableAlias)
                ? column.AggregateSecondColumn
                : $"{column.AggregateSecondTableAlias}.{column.AggregateSecondColumn}";
            argument += ", " + second;
        }
        else if (column.AggregateSeparator is not null)
        {
            argument += $", '{column.AggregateSeparator.Replace("'", "''", StringComparison.Ordinal)}'";
        }

        return $"{column.AggregateFunction}({argument})";
    }

    /// <summary>
    /// ORDER BY over the rows of an aggregating SELECT. A key is read from the group's output (an alias, an aggregate's
    /// name, a position) and else from the group's first source row, where a qualified column lives: the output holds
    /// bare names, so ORDER BY a.id or b.v after GROUP BY found no value and left the groups unsorted, and so did
    /// ORDER BY 1. An aggregate call (ORDER BY COUNT(*) DESC) is computed over the group's rows.
    /// </summary>
    /// <param name="groups">The aggregated rows, each with the source rows of its group.</param>
    /// <param name="orderBy">The ORDER BY clause.</param>
    private List<Dictionary<string, object>> ApplyAggregateOrderBy(
        List<(Dictionary<string, object> Output, List<Dictionary<string, object>> Rows)> groups,
        OrderByNode? orderBy)
    {
        if (orderBy?.Items.Count is not > 0)
        {
            return [.. groups.Select(static g => g.Output)];
        }

        var keyed = groups.Select(static g => (g.Output, g.Rows, Lookup: GroupLookup(g.Output, g.Rows))).ToList();

        IOrderedEnumerable<(Dictionary<string, object> Output, List<Dictionary<string, object>> Rows, Dictionary<string, object> Lookup)>? ordered = null;
        foreach (var item in orderBy.Items)
        {
            ordered = SortBy(ordered, keyed, GroupOrderKey(item), item.IsAscending, OrderItemComparer(item));
        }

        return [.. ordered!.Select(static entry => entry.Output)];
    }

    /// <summary>
    /// The sort key of one ORDER BY item over an aggregating SELECT's groups: a position reads the output, an aggregate
    /// call is computed over the group's rows, an expression (ORDER BY CASE WHEN COUNT(*) > 1 … END) is evaluated with its
    /// aggregates over the group's rows, and anything else is read from the group's output over its first row.
    /// </summary>
    private Func<(Dictionary<string, object> Output, List<Dictionary<string, object>> Rows, Dictionary<string, object> Lookup), object?> GroupOrderKey(
        OrderByItem item)
    {
        if (item.OrdinalPosition is int position)
        {
            return entry => position >= 1 && position <= entry.Output.Count ? entry.Output.ElementAt(position - 1).Value : null;
        }

        if (item.Expression is { } expression && TryReadAggregateCall(expression, out var aggregate))
        {
            return entry => EvaluateAggregate(aggregate, entry.Rows);
        }

        if (item.Node is { } node)
        {
            return entry => WithAggregateGroup(entry.Rows, () => EvaluateExpression(node, entry.Lookup));
        }

        var select = OrderKeySelector(item);
        return entry => select(entry.Lookup);
    }

    /// <summary>Orders <paramref name="source"/> by <paramref name="key"/>, after the keys already in <paramref name="ordered"/>.</summary>
    private static IOrderedEnumerable<T> SortBy<T>(
        IOrderedEnumerable<T>? ordered,
        IEnumerable<T> source,
        Func<T, object?> key,
        bool ascending,
        IComparer<object?> comparer)
    {
        if (ordered is null)
        {
            return ascending ? source.OrderBy(key, comparer) : source.OrderByDescending(key, comparer);
        }

        return ascending ? ordered.ThenBy(key, comparer) : ordered.ThenByDescending(key, comparer);
    }

    /// <summary>
    /// Evaluates one aggregate function over one group, honouring its <c>FILTER (WHERE …)</c> predicate and
    /// <c>WITHIN GROUP (ORDER BY …)</c> key list when present. Counts are <see cref="long"/> (SQLite's INTEGER) and
    /// string aggregates join with the statement's separator, defaulting to a comma.
    /// </summary>
    /// <param name="column">The aggregate column.</param>
    /// <param name="group">The rows of the group.</param>
    /// <returns>The aggregate value.</returns>
    private object? EvaluateAggregate(ColumnNode column, List<Dictionary<string, object>> group)
    {
        // json_group_object(name, value) is the only two-column aggregate: it needs both column references per row.
        if (column.AggregateFunction == "JSON_GROUP_OBJECT" && !string.IsNullOrEmpty(column.AggregateSecondColumn))
        {
            var nameReference = new ColumnReferenceNode { TableAlias = column.TableAlias, ColumnName = column.Name };
            var valueReference = new ColumnReferenceNode
            {
                TableAlias = column.AggregateSecondTableAlias,
                ColumnName = column.AggregateSecondColumn,
            };
            return JsonSqlFunctions.JsonGroupObject(
                group.Select(row => (GetValue(row, nameReference), GetValue(row, valueReference))));
        }

        var rows = group;
        if (column.AggregateFilter is { } filter)
        {
            rows = rows.FindAll(row => IsTruthy(EvaluateExpression(filter, row)));
        }

        if (column.AggregateOrderBy is { Count: > 0 } orderBy)
        {
            rows = ApplyOrderBy(rows, new OrderByNode { Items = orderBy }, keyFor: null);
        }

        var reference = new ColumnReferenceNode { TableAlias = column.TableAlias, ColumnName = column.Name };
        return EvaluateAggregate(
            column.AggregateFunction!,
            column.Name is "*" or "" ? null : row => GetValue(row, reference),
            column.AggregateDistinct,
            column.AggregateSeparator,
            rows);
    }

    /// <summary>
    /// Evaluates an aggregate call inside an expression (a HAVING condition) over the group being filtered.
    /// </summary>
    private object? EvaluateAggregateCall(FunctionCallNode func, List<Dictionary<string, object>> group)
    {
        // Issue #958: the ANSI SQL:2023 aggregate value functions take an arbitrary expression per row, an optional
        // ORDER BY of their own and an optional ABSENT ON NULL clause (the marker argument).
        if (string.Equals(func.FunctionName, JsonAnsiFunctions.ArrayAggregateFunction, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(func.FunctionName, JsonAnsiFunctions.ObjectAggregateFunction, StringComparison.OrdinalIgnoreCase))
        {
            return EvaluateJsonAnsiAggregate(func, group);
        }

        // json_group_object takes two arguments (name, value), so it cannot go through the single-valueOf overload.
        if (func.Arguments.Count == 2 &&
            string.Equals(func.FunctionName, "JSON_GROUP_OBJECT", StringComparison.OrdinalIgnoreCase))
        {
            var keyArgument = func.Arguments[0];
            var valueArgument = func.Arguments[1];
            return JsonSqlFunctions.JsonGroupObject(
                group.Select(row => (EvaluateJsonAggregateArgument(keyArgument, row), EvaluateJsonAggregateArgument(valueArgument, row))));
        }

        bool jsonAggregate = func.FunctionName.StartsWith("JSON_GROUP_", StringComparison.OrdinalIgnoreCase);
        var argument = func.Arguments.Count > 0 ? func.Arguments[0] : null;

        // `group_concat(v, ',' ORDER BY id DESC)` (SQLite 3.44, issue #949): the call's own ORDER BY sorts the group's
        // rows before the aggregate reads them, the same rows `WITHIN GROUP (ORDER BY …)` sorts. The aggregate still
        // skips NULLs, as group_concat does today.
        var rows = func.OrderBy is { Count: > 0 } callOrderBy
            ? ApplyOrderBy(group, new OrderByNode { Items = callOrderBy })
            : group;

        return EvaluateAggregate(
            func.FunctionName,
            argument is null or ColumnReferenceNode { ColumnName: "*" } ? null
                : row => jsonAggregate ? EvaluateJsonAggregateArgument(argument, row) : EvaluateExpression(argument, row),
            func.IsDistinct,
            func.Arguments.Count > 1 && func.Arguments[1] is LiteralNode { Value: string separator } ? separator : null,
            rows);
    }

    /// <summary>
    /// Evaluates <c>JSON_ARRAYAGG(v [ORDER BY ...] [NULL|ABSENT ON NULL])</c> or
    /// <c>JSON_OBJECTAGG([KEY] k VALUE v [NULL|ABSENT ON NULL])</c> over a group's rows (issue #958): the call's own
    /// <c>ORDER BY</c> sorts the rows first, <c>DISTINCT</c> keeps one copy of each value, and the <c>ABSENT ON NULL</c>
    /// marker argument drops the NULL values (or the pairs with a NULL value).
    /// </summary>
    /// <param name="func">The aggregate call.</param>
    /// <param name="group">The rows of the group.</param>
    /// <returns>The JSON text.</returns>
    private object? EvaluateJsonAnsiAggregate(FunctionCallNode func, List<Dictionary<string, object>> group)
    {
        var rows = func.OrderBy is { Count: > 0 } callOrderBy
            ? ApplyOrderBy(group, new OrderByNode { Items = callOrderBy })
            : group;
        bool absentOnNull = func.Arguments.Count > 0 && func.Arguments[^1] is LiteralNode literal &&
            JsonAnsiFunctions.IsAbsentOnNullMarker(literal.Value);
        if (string.Equals(func.FunctionName, JsonAnsiFunctions.ObjectAggregateFunction, StringComparison.OrdinalIgnoreCase))
        {
            if (func.Arguments.Count < 2)
            {
                throw new InvalidOperationException("json_objectagg() takes a key and a value");
            }

            var keyArgument = func.Arguments[0];
            var valueArgument = func.Arguments[1];
            return JsonAnsiFunctions.ObjectAggregate(
                rows.Select(row => (
                    EvaluateJsonAggregateArgument(keyArgument, row),
                    EvaluateJsonAggregateArgument(valueArgument, row))),
                absentOnNull);
        }

        if (func.Arguments.Count < 1)
        {
            throw new InvalidOperationException("json_arrayagg() takes a value");
        }

        var argument = func.Arguments[0];
        var values = rows.Select(row => EvaluateJsonAggregateArgument(argument, row)).ToList();
        if (func.IsDistinct)
        {
            var unique = new List<object?>();
            foreach (var value in values.Where(static value => value is not null and not DBNull))
            {
                if (!unique.Exists(seen => CompareValues(seen, value) == 0))
                {
                    unique.Add(value);
                }
            }

            values = unique;
        }

        return JsonAnsiFunctions.ArrayAggregate(values, absentOnNull);
    }

    /// <summary>
    /// Evaluates one argument of a JSON aggregate: a <c>json(...)</c> or <c>json_object(...)</c> call keeps its JSON
    /// wrapper (the generic expression path unwraps it to plain text), so <c>json_group_array(json(x))</c> emits the
    /// wrapped value verbatim, as SQLite does.
    /// </summary>
    /// <param name="argument">The aggregate's argument expression.</param>
    /// <param name="row">The row being read.</param>
    /// <returns>The argument's value, a <see cref="JsonSqlFunctions.JsonText"/> for a JSON wrapper.</returns>
    private object? EvaluateJsonAggregateArgument(ExpressionNode argument, Dictionary<string, object> row) =>
        argument is FunctionCallNode func ? EvaluateFunctionCallInRow(func, row) : EvaluateExpression(argument, row);

    /// <summary>True when <paramref name="func"/> is an aggregate: one of SQLite's, MIN and MAX with one argument.</summary>
    private static bool IsAggregateCall(FunctionCallNode func) =>
        func.FunctionName.ToUpperInvariant() switch
        {
            "COUNT" or "SUM" or "AVG" or "TOTAL" or "GROUP_CONCAT" or "STRING_AGG" or "LISTAGG" or
                "JSON_GROUP_ARRAY" or "JSON_GROUP_OBJECT" or
                JsonAnsiFunctions.ArrayAggregateFunction or JsonAnsiFunctions.ObjectAggregateFunction => true,
            "MIN" or "MAX" => func.Arguments.Count == 1,
            _ => false,
        };

    /// <summary>
    /// Evaluates an aggregate over a group. <paramref name="valueOf"/> is <see langword="null"/> for <c>COUNT(*)</c>;
    /// with <paramref name="distinct"/> each distinct non-NULL value is read once.
    /// </summary>
    private static object? EvaluateAggregate(
        string functionName,
        Func<Dictionary<string, object>, object?>? valueOf,
        bool distinct,
        string? separator,
        List<Dictionary<string, object>> group)
    {
        var function = functionName.ToUpperInvariant();
        if (valueOf is null)
        {
            return function == "COUNT"
                ? (long)group.Count
                : throw new NotSupportedException($"{functionName}(*) is not an aggregate.");
        }

        // json_group_array keeps the NULLs: SQLite emits a NULL row as JSON null inside the array, while every other
        // aggregate here skips them.
        var rows = group.Select(valueOf).ToList();
        var values = rows.Where(static value => value is not null and not DBNull).ToList();

        // COUNT(DISTINCT b.aid) counted every row: the DISTINCT was read and dropped.
        if (distinct)
        {
            var unique = new List<object?>(values.Count);
            foreach (var value in values.Where(value => !unique.Exists(seen => CompareValues(seen, value) == 0)))
            {
                unique.Add(value);
            }

            values = unique;
        }

        switch (function)
        {
            case "COUNT":
                return (long)values.Count;
            case "JSON_GROUP_ARRAY":
                // SQLite's json_group_array over the group's values in row order; a NULL row is JSON null, so this
                // reads the unfiltered rows (DISTINCT keeps the non-NULL dedupe every other aggregate uses).
                return JsonSqlFunctions.JsonGroupArray(distinct ? values : rows);
            case "GROUP_CONCAT" or "STRING_AGG" or "LISTAGG":
                // SQLite answers NULL when a group holds no non-NULL value (CastleSoft's PR #694 pinned it); joining an
                // empty list returned the empty string instead.
                return values.Count == 0
                    ? null
                    : string.Join(
                        separator ?? ",",
                        values.Select(value => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty));
            case "SUM":
                return values.Count == 0 ? null : SumValues(values);
            case "TOTAL":
                // total() is always a real, also now that SumValues keeps an integer sum boxed as a long.
                return Convert.ToDouble(SumValues(values) ?? 0.0, CultureInfo.InvariantCulture);
            case "AVG":
                return values.Count == 0
                    ? null
                    : values.Average(value => value is double d ? d : SqlScalarExpression.ToReal(value));
            case "MIN":
                return values.Count == 0 ? null : values.Aggregate(static (left, right) => CompareValues(left, right) <= 0 ? left : right);
            case "MAX":
                return values.Count == 0 ? null : values.Aggregate(static (left, right) => CompareValues(left, right) >= 0 ? left : right);
            default:
                throw new NotSupportedException($"Aggregate function '{functionName}' is not supported.");
        }
    }

    /// <summary>
    /// Sums a group's values, keeping integer input an integer (SQLite's SUM returns INTEGER for integer input).
    /// </summary>
    /// <param name="values">The non-null values.</param>
    /// <returns>The sum, or <see langword="null"/> when nothing in the group is numeric.</returns>
    private static object? SumValues(List<object?> values)
    {
        double total = 0;
        bool allIntegral = true;
        foreach (var value in values)
        {
            switch (value)
            {
                case int i:
                    total += i;
                    break;
                case long l:
                    total += l;
                    break;
                case decimal m when SqlScalarExpression.IsIntegralDecimal(m, out var integral):
                    // A NUMERIC column's integral value is an integer (see SqlScalarExpression.ToNumber).
                    total += integral;
                    break;
                case double d:
                    total += d;
                    allIntegral = false;
                    break;
                case string text when long.TryParse(text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsedInteger):
                    // Text that parses fully as an integer sums as an integer ('2' + 3 is 5); '2.0', '2e0' and '12abc'
                    // are reals, matching SQLite's numeric affinity.
                    total += parsedInteger;
                    break;
                default:
                    // SQLite coerces a non-numeric value by its numeric prefix: '12abc' is 12 and 'abc' is 0.
                    // Convert.ToDouble threw a FormatException on any text that did not parse.
                    allIntegral = false;
                    total += SqlScalarExpression.ToReal(value);
                    break;
            }
        }

        // Keep the long boxed as a long: `allIntegral ? (long)total : total` unified both arms to double, so a window
        // or recursive-CTE SUM over integers answered a real (typeof 'real', 3.0) instead of SQLite's integer.
        if (allIntegral)
        {
            return (long)total;
        }

        return total;
    }

    private List<Dictionary<string, object>> ApplyProjection(
        List<Dictionary<string, object>> rows,
        List<ColumnNode> columns,
        FromNode? from,
        Dictionary<string, object>? outerRow = null)
    {
        if (from is not null && columns.Exists(static c => c.IsWildcard && !string.IsNullOrEmpty(c.TableAlias)))
        {
            columns = ExpandQualifiedWildcards(columns, from, rows);
        }

        if (columns.Count == 0 || columns.Any(static c => c.IsWildcard))
        {
            // `SELECT *` over a join: every source's columns once, in FROM and JOIN order, keyed alias.column as the legacy
            // join path keys them. The joined rows carry each column bare, alias-qualified and table-qualified, and all
            // three came back, so `SELECT * FROM a JOIN b …` with a subquery, or over a CTE, answered each column 3 times.
            if (columns is [{ IsWildcard: true, TableAlias: null or "" }] && from is { Joins.Count: > 0 } &&
                StarSources(from) is { } sources)
            {
                return rows.ConvertAll(row => ProjectStarOverSources(row, sources));
            }

            // A derived table's rows carry both the bare and the alias-qualified form of every column, so `SELECT *`
            // over one returned each column twice (`t.name, name, t.kind, kind`) — issue #685 row 6. Project the derived
            // table's own output columns instead. A derived table with joins keeps the row as-is: `*` there legitimately
            // spans every joined table.
            if (from is { Joins.Count: 0 } &&
                (from.ColumnAliases.Count > 0 ||
                 (from.Subquery is not null && from.Subquery.Columns.Count > 0 &&
                  !from.Subquery.Columns.Any(static c => c.IsWildcard))))
            {
                // A repeated name is the derived table's `name:1`, `name:2` (ProjectionKeyNameNormalizer.AddColumn): read
                // by its bare name, every repeat answered the first column's value.
                var derivedColumnNames = from.ColumnAliases.Count > 0
                    ? from.ColumnAliases
                    : from.Subquery!.Columns.Select(static c => c.Alias ?? c.Name).ToList();
                return [.. rows.Select(row =>
                {
                    var derived = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                    foreach (var name in derivedColumnNames)
                    {
                        ProjectionKeyNameNormalizer.AddColumn(derived, name, GetValue(row, name));
                    }

                    return derived;
                })];
            }

            // A derived table whose own SELECT list is `*` has no static column list to project from. Its rows still
            // carry the qualified alias and bare keys added by QualifyDerivedRows, so copy only the bare keys: a view
            // defined as `SELECT * FROM t` otherwise answered `v.a, a, v.b, b` (issue #851).
            if (from is { Joins.Count: 0, Subquery: not null } &&
                from.Subquery.Columns.Any(static c => c.IsWildcard) &&
                columns.Any(static c => c.IsWildcard))
            {
                return [.. rows.Select(static row =>
                {
                    var bare = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                    foreach (var (key, value) in row)
                    {
                        if (!key.Contains('.', StringComparison.Ordinal) &&
                            !Constants.PersistenceConstants.IsHiddenInternalColumnName(key))
                        {
                            bare[key] = value;
                        }
                    }

                    return bare.Count > 0 ? bare : new Dictionary<string, object>(row, StringComparer.OrdinalIgnoreCase);
                })];
            }

            // One table, no join: its rows carry each column bare and qualified (`id, a.id, name, a.name`), so `SELECT *`
            // with an IN subquery, or as an arm of a UNION, answered every column twice. The bare columns are the row.
            // A select with no columns at all (an internal shape, not SQL) keeps the row as it is.
            if (from is { Subquery: null, Joins.Count: 0 } && columns.Exists(static c => c.IsWildcard))
            {
                return [.. rows.Select(static row =>
                {
                    var bare = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                    foreach (var (key, value) in row)
                    {
                        // A hidden column (read for a rowid the statement names) is not one of `*`'s columns.
                        if (!key.Contains('.', StringComparison.Ordinal) && !Constants.PersistenceConstants.IsHiddenInternalColumnName(key))
                        {
                            bare[key] = value;
                        }
                    }

                    return bare.Count > 0 ? bare : new Dictionary<string, object>(row, StringComparer.OrdinalIgnoreCase);
                })];
            }

            return [.. rows.Select(static row => new Dictionary<string, object>(
                row.Where(static pair => !Constants.PersistenceConstants.IsHiddenInternalColumnName(pair.Key)), StringComparer.OrdinalIgnoreCase))];
        }

        ProjectionKeyNameNormalizer.ThrowIfExplicitAliasCollisions(
            columns.Select(c => c.Alias));

        var outputNameCounts = ProjectionKeyNameNormalizer.BuildDuplicateCounts(
            columns.Where(c => string.IsNullOrWhiteSpace(c.Alias)).Select(c => c.Name));

        var projected = new List<Dictionary<string, object>>(rows.Count);
        foreach (var row in rows)
        {
            // In a correlated subquery the select list can read the enclosing row (SELECT outer_col + inner_col).
            // Inner columns win on a name collision; wildcard paths above deliberately stay on the inner row.
            var valueRow = outerRow is null ? row : MergeRows(row, outerRow);
            var output = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            foreach (var column in columns)
            {
                object? value;
                if (column.Expression is not null)
                {
                    // A window function's value belongs to the row it was computed for (ApplyWindowFunctions), not to
                    // the merged copy a correlated subquery reads: on the copy it was NULL, so COUNT(*) OVER (…) in a
                    // derived table of a correlated subquery answered nothing.
                    value = EvaluateExpression(column.Expression, HasWindowCall(column.Expression) ? row : valueRow);
                }
                else
                {
                    // A view (or derived table) is expanded from its own projection, so a column it does not expose is the
                    // "no such column" SQLite refuses. It used to be written out as null, so the query "succeeded" with an
                    // empty column that does not exist.
                    //
                    // Qualified references are judged too — a derived table re-qualifies its output with its own alias and a
                    // join emits NULL placeholders for a side that has no rows, so a row is authoritative for both forms. The
                    // shared predicate is RowHasKey, the same one the simple-select path uses.
                    if (string.IsNullOrWhiteSpace(column.TableAlias) && !SqlParser.RowHasKey(valueRow, column.Name) &&
                        SqlParser.TryEvaluateCurrentTimeKeyword(column.Name, out var keywordValue))
                    {
                        // CURRENT_TIMESTAMP, CURRENT_DATE and CURRENT_TIME are read by the parser as columns.
                        ProjectionKeyNameNormalizer.AddColumn(
                            output,
                            ProjectionKeyNameNormalizer.ResolveOutputName(column.Name, column.TableAlias, column.Alias, outputNameCounts),
                            keywordValue!);
                        continue;
                    }

                    if (column.IsDoubleQuoted && !SqlParser.RowHasKey(valueRow, column.Name))
                    {
                        // SQLite reads a double-quoted name that no source has as a string literal.
                        ProjectionKeyNameNormalizer.AddColumn(
                            output,
                            ProjectionKeyNameNormalizer.ResolveOutputName(column.Name, column.TableAlias, column.Alias, outputNameCounts),
                            column.Name);
                        continue;
                    }

                    if (SqlParser.IsPlainColumnReference(column.Name) && !SqlParser.RowHasKey(valueRow, column.Name))
                    {
                        var requested = string.IsNullOrWhiteSpace(column.TableAlias)
                            ? column.Name
                            : $"{column.TableAlias}.{column.Name}";
                        throw new InvalidOperationException($"no such column: {requested}");
                    }

                    value = !string.IsNullOrWhiteSpace(column.TableAlias)
                        ? GetValue(valueRow, new ColumnReferenceNode
                        {
                            TableAlias = column.TableAlias,
                            ColumnName = column.Name
                        })
                        : GetValue(valueRow, column.Name);
                }

                var outputName = ProjectionKeyNameNormalizer.ResolveOutputName(
                    column.Name,
                    column.TableAlias,
                    column.Alias,
                    outputNameCounts);

                ProjectionKeyNameNormalizer.AddColumn(output, outputName, value);
            }

            projected.Add(output);
        }

        return projected;
    }

    private object? EvaluateExpression(ExpressionNode expression, Dictionary<string, object> row)
    {
        return expression switch
        {
            FunctionCallNode func => JsonSqlFunctions.Unwrap(EvaluateFunctionCallInRow(func, row)),
            LiteralNode literal => literal.Value,
            ColumnReferenceNode column => GetValue(row, column),
            BinaryExpressionNode binary => EvaluateBinaryValueExpression(binary, row),
            // x IN (...) as a value is 1, 0, or NULL (it used to fall through to NULL for every row).
            InExpressionNode inExpression => EvaluateInExpressionTernary(inExpression, row) switch
            {
                true => 1L,
                false => 0L,
                _ => null,
            },
            ParameterNode parameter => ResolveParameter(parameter.ParameterName),
            // Issue #685 row 3: a correlated scalar subquery in the select list used to be NULL for every row.
            SubqueryExpressionNode subquery => EvaluateScalarSubquery(subquery, row),
            // Issue #685 row 4: CASE in the select list.
            CaseExpressionNode caseExpression => EvaluateCase(caseExpression, row),
            WindowFunctionNode window => WindowValue(window, row),
            _ => null
        };
    }

    /// <summary>
    /// Evaluates a scalar subquery for one outer row: SQLite takes the first column of the first row and yields NULL when
    /// the subquery returns no row.
    /// </summary>
    /// <param name="subquery">The subquery expression.</param>
    /// <param name="outerRow">The row of the enclosing query, so correlated references resolve.</param>
    /// <returns>The first column of the subquery's first row.</returns>
    private object? EvaluateScalarSubquery(SubqueryExpressionNode subquery, Dictionary<string, object> outerRow)
    {
        var rows = ExecuteSubquery(subquery.Query, outerRow);
        if (rows.Count == 0 || rows[0].Count == 0)
        {
            return null;
        }

        return rows[0].Values.FirstOrDefault();
    }

    /// <summary>
    /// Evaluates a <c>CASE</c> expression for one row: the simple form compares the operand with each <c>WHEN</c> value,
    /// the searched form tests each <c>WHEN</c> as a condition, and the first match wins. No match yields <c>ELSE</c>, or
    /// NULL when the expression has none.
    /// </summary>
    /// <param name="node">The case expression.</param>
    /// <param name="row">The current row.</param>
    /// <returns>The matching branch's value.</returns>
    private object? EvaluateCase(CaseExpressionNode node, Dictionary<string, object> row)
    {
        var matched = node.Operand is null
            ? node.Whens.Find(when => EvaluateCondition(when.Condition, row))
            : MatchSimpleCase(node, row);
        if (matched is not null)
        {
            return EvaluateExpression(matched.Result, row);
        }

        return node.Else is null ? null : EvaluateExpression(node.Else, row);
    }

    /// <summary>
    /// The first WHEN of a simple CASE whose value equals the operand, or null. A NULL equals nothing, so
    /// CASE NULL WHEN NULL … takes the ELSE, as in SQLite.
    /// </summary>
    private CaseWhenNode? MatchSimpleCase(CaseExpressionNode node, Dictionary<string, object> row)
    {
        var operand = EvaluateExpression(node.Operand!, row);
        if (operand is null or DBNull)
        {
            return null;
        }

        var operandAffinity = AffinityOf(node.Operand, operand);
        return node.Whens.Find(when =>
        {
            var candidate = EvaluateExpression(when.Condition, row);
            return candidate is not null and not DBNull &&
                   SqlScalarExpression.TryCompareWithAffinity(
                       operand, operandAffinity, candidate, AffinityOf(when.Condition, candidate), false, out var comparison) &&
                   comparison == 0;
        });
    }

    /// <summary>
    /// Resolves a parameter value using the parameters supplied to this executor.
    /// </summary>
    private object? ResolveParameter(string parameterName)
    {
        if (_parameters.TryGetValue(parameterName, out var value))
            return value;

        // Also try without leading @ or : — and with it stripped from the dictionary side, the way ParameterBinder.Bind
        // normalises its keys (issue #674).
        var cleanName = parameterName.TrimStart('@', ':');
        if (_normalizedParameters.TryGetValue(cleanName, out value))
            return value;

        // A placeholder without a value is an error, as the binder reports it — never a silent NULL.
        throw new ArgumentException($"Missing required parameter: @{cleanName}");
    }

    private object? EvaluateFunctionCallInRow(FunctionCallNode func, Dictionary<string, object> row)
    {
        if (_aggregateGroup is { } group && IsAggregateCall(func))
        {
            return EvaluateAggregateCall(func, group);
        }

        if (func.FunctionName.Equals("GROUPING", StringComparison.OrdinalIgnoreCase))
        {
            return EvaluateGroupingFunction(func);
        }

        if (func.FunctionName.Equals("UNIQUE", StringComparison.OrdinalIgnoreCase) &&
            func.Arguments.Count == 1 && func.Arguments[0] is SubqueryExpressionNode uniqueSubquery)
        {
            return EvaluateUniquePredicate(uniqueSubquery, row) switch
            {
                true => 1L,
                false => 0L,
                _ => null,
            };
        }

        var name = func.FunctionName.ToUpperInvariant();

        // A JSON writer emits a JSON-subtyped argument verbatim (issue #952, SQLite's wrapper rule); every other call
        // reads its arguments as values, so the wrapper is unwrapped on the way in.
        bool keepJsonSubtype = JsonSqlFunctions.IsJsonWriterFunction(name);
        var args = new object?[func.Arguments.Count];
        for (int i = 0; i < func.Arguments.Count; i++)
        {
            // A stored NULL is DBNull: as an argument it is SQL NULL, or upper(name) of a NULL name was '' (and
            // upper(name) || '-' was '-' where SQLite answers NULL).
            var value = keepJsonSubtype && func.Arguments[i] is FunctionCallNode nested
                ? EvaluateFunctionCallInRow(nested, row)
                : EvaluateExpression(func.Arguments[i], row);
            args[i] = value is DBNull ? null : value;
        }

        object? EvalConditional()
        {
            if (args.Length != 3)
                return null;

            return IsTruthy(args[0]) ? args[1] : args[2];
        }

        object? EvalFallback()
        {
            if (SqlScalarExpression.TryInvokeScalarFunction(name, args, out var shared))
                return shared;

            // The dialect profile functions answer from the connection (OBJECT_ID, OBJECT_NAME, COL_NAME, DB_NAME, …):
            // a row-level expression that reads them — `WHERE object_id = OBJECT_ID('t')`, the way a T-SQL client
            // filters sys.* (issue #937) — used to fail with "no such function" because only the SELECT list was
            // routed to them.
            if (SqlScalarExpression.IsTSqlProfileActive && TsqlSqlFunctions.IsTsqlFunction(name))
                return TsqlSqlFunctions.Evaluate(name, args, SqlScalarExpression.CurrentConnection);

            if (SqlFunctionNames.IsKnown(name))
                return null;

            throw SqlFunctionNames.NoSuchFunction(func.FunctionName);
        }

        return name switch
        {
            "CAST" => args.Length == 2 && args[1] is string typeName ? SqlScalarExpression.CastTo(args[0], typeName) : null,
            "COALESCE" => args.FirstOrDefault(a => a is not null and not DBNull),
            "IFNULL" => args.Length == 2 ? (args[0] is null or DBNull ? args[1] : args[0]) : null,
            "NULLIF" => args.Length == 2 ? EvalNullIf(args) : null,
            "MIN" or "MAX" when args.Length >= 2 => EvalScalarMinMax(name, args),
            "IIF" or "IF" => EvalConditional(),
            "TYPEOF" => args.Length == 1 ? (object?)(args[0] switch
            {
                null or DBNull => "null",
                int or long => "integer",
                decimal m when SqlScalarExpression.IsIntegralDecimal(m, out _) => "integer",
                double or float or decimal => "real",
                string => "text",
                bool => "integer",
                byte[] => "blob",
                _ => "text"
            }) : null,
            "ABS" => args.Length == 1 ? SqlScalarExpression.AbsValue(args[0]) : null,
            "ROUND" => args.Length >= 1 && args.Length <= 2 ? EvalRound(args) : null,
            "UPPER" => args.Length == 1 ? SqlScalarExpression.UpperValue(args[0]) : null,
            "LOWER" => args.Length == 1 ? SqlScalarExpression.LowerValue(args[0]) : null,
            "LENGTH" => args.Length == 1 ? SqlScalarExpression.SqliteLengthValue(args[0]) : null,
            // TRIM/LTRIM/RTRIM with a character set (SQLite's two-argument form, and ANSI TRIM(… FROM …)) are the
            // shared evaluator's, so both paths agree; it was one argument only here, answering NULL for two.
            "TRIM" or "LTRIM" or "RTRIM" => SqlScalarExpression.TryInvokeScalarFunction(name, args, out var trimmed) ? trimmed : null,
            "SUBSTR" or "SUBSTRING" => EvalSubstr(args),
            "REPLACE" => args.Length == 3 ? (object?)args[0]?.ToString()?.Replace(args[1]?.ToString() ?? "", args[2]?.ToString() ?? "") : null,
            "INSTR" => args.Length == 2 ? EvalInstr(args) : null,
            "SIGN" => args.Length == 1 ? (object?)(args[0] switch
            {
                double d => Math.Sign(d),
                int i => Math.Sign(i),
                long l => Math.Sign(l),
                _ => 0
            }) : null,
            // CEIL, FLOOR, MOD, POW, SQRT, CHAR, UNICODE, UNHEX and the scalar MIN and MAX are the shared evaluator's, below,
            // so both paths agree.
            "RANDOM" => (object?)Random.Shared.NextInt64(),
            // COLLATE NOCASE wraps an operand in the AST parser; its value is the operand's (the comparison reads it).
            "NOCASE" => args.Length == 1 ? args[0] : null,
            // NULL for a function another path answers (an aggregate here is the caller's); refused when none does.
            _ => EvalFallback(),
        };
    }

    /// <summary>
    /// <c>NULLIF(x, y)</c> with SQLite's storage-class comparison: returns NULL when x equals y. Function arguments
    /// carry no column affinity, so <c>NULLIF('1', 1)</c> is the text '1' and <c>NULLIF(id, '1')</c> on an INTEGER
    /// column is the integer 1.
    /// </summary>
    private static object? EvalNullIf(object?[] args)
    {
        var left = args[0];
        var right = args[1];
        if (left is null or DBNull || right is null or DBNull)
        {
            return left;
        }

        return SqlScalarExpression.TryCompare(left, right, out var comparison) && comparison == 0
            ? null
            : left;
    }

    /// <summary>
    /// Scalar <c>min(a, b, …)</c> / <c>max(a, b, …)</c>: NULL when any argument is NULL, otherwise the argument SQLite's
    /// storage-class comparison picks (arguments have no column affinity), returned as that value — <c>max('1', 1)</c>
    /// is the text '1', <c>min('1', 1)</c> the integer 1.
    /// </summary>
    private static object? EvalScalarMinMax(string name, object?[] args)
    {
        if (Array.Exists(args, static value => value is null))
        {
            return null;
        }

        int bestIndex = 0;
        for (int i = 1; i < args.Length; i++)
        {
            if (SqlScalarExpression.TryCompare(args[i], args[bestIndex], out var comparison) &&
                ((name == "MIN" && comparison < 0) || (name == "MAX" && comparison > 0)))
            {
                bestIndex = i;
            }
        }

        return args[bestIndex];
    }

    private static bool IsTruthy(object? value) => value switch
    {
        bool b => b,
        int i => i != 0,
        long l => l != 0,
        double d => d != 0,
        string s => !string.IsNullOrEmpty(s),
        null or DBNull => false,
        _ => true
    };

    private static double? ToDouble(object? value) => value switch
    {
        double d => d,
        int i => i,
        long l => l,
        float f => f,
        _ => null
    };

    private static int? ToInt(object? value) => value switch
    {
        int i => i,
        long l => (int)l,
        double d => (int)d,
        _ => null
    };

    private static object? EvalRound(object?[] args)
    {
        if (ToDouble(args[0]) is not double d) return null;
        int digits = args.Length == 2 && ToInt(args[1]) is int di ? di : 0;
        return (object?)Math.Round(d, digits, MidpointRounding.AwayFromZero);
    }

    private static object? EvalSubstr(object?[] args)
    {
        if (args.Length < 2 || args.Length > 3) return null;
        if (args[0]?.ToString() is not string str) return null;
        if (ToInt(args[1]) is not int start || start < 1) return null;
        int maxLen = str.Length - start + 1;
        if (maxLen < 0) return "";
        int len = args.Length == 3 && ToInt(args[2]) is int l ? Math.Min(l, maxLen) : maxLen;
        return (object?)str.Substring(start - 1, Math.Max(0, len));
    }

    private static object? EvalInstr(object?[] args)
    {
        if (args[0]?.ToString() is string str && args[1]?.ToString() is string substr)
        {
            int idx = str.IndexOf(substr, StringComparison.Ordinal);
            return (object?)(idx >= 0 ? idx + 1 : 0);
        }
        return (object?)0;
    }

    /// <summary>
    /// The value of a condition used as a value, as SQLite gives it: a comparison is 1, 0 or NULL, compared as a WHERE
    /// compares (<see cref="SqlScalarExpression.TryCompare"/>); any other operator (AND, LIKE, IS NULL …) is 1 or 0 as
    /// <see cref="EvaluateCondition"/> tests it. This returned NULL for every one, so <c>iif(id = 1, 'y', 'n')</c> took
    /// its else branch for every row.
    /// </summary>
    private object? EvaluateBinaryValueExpression(BinaryExpressionNode binary, Dictionary<string, object> row)
    {
        // SQL:2016: x IS [NOT] JSON [...] as a value is 1 / 0, never unknown.
        if (IsJsonPredicateOperator(binary.Operator))
        {
            var jsonValue = binary.Left is null ? null : EvaluateExpression(binary.Left, row);
            return EvaluateIsJsonPredicate(binary.Operator, jsonValue) ? 1L : 0L;
        }

        if (binary.Operator is IsTrueKeyword or IsNotTrueKeyword or IsFalseKeyword or IsNotFalseKeyword or IsUnknownKeyword or IsNotUnknownKeyword)
        {
            var truthValue = binary.Left is null ? null : EvaluateExpression(binary.Left, row);
            return IsTruthPredicate(binary.Operator, truthValue) ? 1L : 0L;
        }

        if (TrySplitQuantifiedOperator(binary.Operator.ToUpperInvariant(), out var quantifiedOp, out var quantifiedKind))
        {
            return EvaluateQuantifiedComparison(binary, quantifiedOp, quantifiedKind, row) switch
            {
                true => 1L,
                false => 0L,
                _ => null,
            };
        }

        if (binary.Operator is SimilarTo or NotSimilarTo)
        {
            if (binary.Left is null || binary.Right is null)
            {
                return null;
            }

            var similarLeft = EvaluateExpression(binary.Left, row);
            var similarRight = EvaluateExpression(binary.Right, row);
            if (similarLeft is null or DBNull || similarRight is null or DBNull)
            {
                return null;
            }

            bool similar = SqlSimilarTo.IsMatch(
                SqlScalarExpression.ToText(similarLeft), SqlScalarExpression.ToText(similarRight));
            bool matches = binary.Operator == SimilarTo ? similar : !similar;
            return matches ? 1L : 0L;
        }

        if (binary.Operator is IsDistinctFrom or IsNotDistinctFrom)
        {
            var distinctLeft = binary.Left is null ? null : EvaluateExpression(binary.Left, row);
            var distinctRight = binary.Right is null ? null : EvaluateExpression(binary.Right, row);
            bool distinct = ValuesDistinct(
                distinctLeft, AffinityOf(binary.Left, distinctLeft),
                distinctRight, AffinityOf(binary.Right, distinctRight));
            bool isDistinct = binary.Operator == IsDistinctFrom ? distinct : !distinct;
            return isDistinct ? 1L : 0L;
        }

        if (binary.Operator is "=" or "!=" or "<>" or "<" or "<=" or ">" or ">=")
        {
            if (binary.Left is null || binary.Right is null)
            {
                return null;
            }

            var leftValue = EvaluateExpression(binary.Left, row);
            var rightValue = EvaluateExpression(binary.Right, row);
            bool noCase = IsNoCaseOperand(binary.Left) || IsNoCaseOperand(binary.Right);
            if (!SqlScalarExpression.TryCompareWithAffinity(
                    leftValue, AffinityOf(binary.Left, leftValue),
                    rightValue, AffinityOf(binary.Right, rightValue),
                    noCase, out var c))
            {
                return null;
            }

            bool holds = binary.Operator switch
            {
                "=" => c == 0,
                "!=" or "<>" => c != 0,
                "<" => c < 0,
                "<=" => c <= 0,
                ">" => c > 0,
                _ => c >= 0,
            };
            return holds ? 1L : 0L;
        }

        // Arithmetic, bitwise operators and concatenation, by the shared evaluator's rules: an integer stays an
        // integer, / between two integers truncates, and NULL in either operand is NULL.
        if (binary.Operator is "+" or "-" or "*" or "/" or "%" or "||" or "&" or "|" or "<<" or ">>")
        {
            return SqlScalarExpression.EvaluateBinary(
                binary.Operator,
                binary.Left is null ? null : EvaluateExpression(binary.Left, row),
                binary.Right is null ? null : EvaluateExpression(binary.Right, row));
        }

        return EvaluateCondition(binary, row) ? 1L : 0L;
    }

    /// <param name="rows">The rows to sort.</param>
    /// <param name="orderBy">The ORDER BY clause.</param>
    /// <param name="rowsAreProjected">
    /// Whether <paramref name="rows"/> are already the result columns, in order, as a compound SELECT's are: an ORDER BY
    /// position (<c>ORDER BY 2</c>) then names the row's column at that position. It was read as the constant 2.
    /// </param>
    /// <param name="keyFor">The key of an item it answers (else <see langword="null"/>), before the item's own.</param>
    private List<Dictionary<string, object>> ApplyOrderBy(
        List<Dictionary<string, object>> rows,
        OrderByNode? orderBy,
        bool rowsAreProjected = false,
        Func<OrderByItem, Func<Dictionary<string, object>, object?>?>? keyFor = null)
    {
        if (orderBy?.Items.Count is not > 0)
        {
            return rows;
        }

        IOrderedEnumerable<Dictionary<string, object>>? ordered = null;
        var selectors = OrderKeySelectors(orderBy, rowsAreProjected, keyFor);
        for (int i = 0; i < orderBy.Items.Count; i++)
        {
            ordered = SortBy(ordered, rows, selectors[i], orderBy.Items[i].IsAscending, OrderItemComparer(orderBy.Items[i]));
        }

        return [.. ordered!];
    }

    /// <summary>The comparer for one ORDER BY item: SQLite's value order, with an explicit NULLS FIRST/LAST override.</summary>
    private static IComparer<object?> OrderItemComparer(OrderByItem item)
    {
        if (item.NullsFirst is not { } nullsFirst)
        {
            return Comparer<object?>.Create(CompareValues);
        }

        // SortBy passes the comparer to OrderBy or OrderByDescending; the latter reverses the comparer, so the null
        // order must be inverted for a descending key to keep NULLS FIRST/LAST independent of the key's direction.
        bool comparerNullsFirst = item.IsAscending ? nullsFirst : !nullsFirst;
        return Comparer<object?>.Create((left, right) =>
        {
            bool leftNull = left is null or DBNull;
            bool rightNull = right is null or DBNull;
            if (leftNull || rightNull)
            {
                if (leftNull && rightNull)
                {
                    return 0;
                }

                return leftNull == comparerNullsFirst ? -1 : 1;
            }

            return CompareValues(left, right);
        });
    }

    /// <summary>The key selectors of an ORDER BY clause, in key order, for sorting and WITH TIES boundaries.</summary>
    /// <param name="orderBy">The ORDER BY clause.</param>
    /// <param name="rowsAreProjected">Whether the rows are the projected result columns.</param>
    /// <param name="keyFor">The alias/expression key override for an item, when any.</param>
    /// <returns>One function per ORDER BY item.</returns>
    private List<Func<Dictionary<string, object>, object?>> OrderKeySelectors(
        OrderByNode? orderBy,
        bool rowsAreProjected,
        Func<OrderByItem, Func<Dictionary<string, object>, object?>?>? keyFor)
    {
        var selectors = new List<Func<Dictionary<string, object>, object?>>();
        if (orderBy?.Items.Count is not > 0)
        {
            return selectors;
        }

        foreach (var item in orderBy.Items)
        {
            if (rowsAreProjected && item.OrdinalPosition is int position)
            {
                selectors.Add(row => position >= 1 && position <= row.Count ? row.ElementAt(position - 1).Value : null);
            }
            else
            {
                selectors.Add(keyFor?.Invoke(item) ?? RowOrderKey(item, rowsAreProjected));
            }
        }

        return selectors;
    }

    /// <summary>
    /// The sort key of one ORDER BY item over rows: a position over projected rows reads that column, an expression of the
    /// statement (ORDER BY CASE … END) is evaluated for the row, and anything else is the item's column or scalar text.
    /// </summary>
    private Func<Dictionary<string, object>, object?> RowOrderKey(OrderByItem item, bool rowsAreProjected)
    {
        if (rowsAreProjected && item.OrdinalPosition is int position)
        {
            return row => position >= 1 && position <= row.Count ? row.ElementAt(position - 1).Value : null;
        }

        return item.Node is { } node ? row => EvaluateExpression(node, row) : OrderKeySelector(item);
    }

    /// <summary>
    /// The sort key of an ORDER BY item that names a select-list alias of an expression (a subquery, a CASE), which the
    /// source rows do not hold: the expression's value for the row. The item read a column no row has, so every row
    /// had the same key and `ORDER BY n DESC, id` sorted by id alone. A name the row holds stays the column's.
    /// </summary>
    private Func<Dictionary<string, object>, object?>? AliasOrderKey(
        OrderByItem item, List<ColumnNode> columns, FromNode? from = null)
    {
        if (item.OrdinalPosition is int position && position >= 1)
        {
            return OrdinalOrderKey(position, columns, from);
        }

        if (item.Expression is not null || !string.IsNullOrWhiteSpace(item.Column.TableAlias) ||
            columns.Find(c => c.Expression is not null &&
                              string.Equals(c.Alias, item.Column.ColumnName, StringComparison.OrdinalIgnoreCase)) is not { } aliased)
        {
            return null;
        }

        var name = item.Column.ColumnName;
        return row => SqlParser.RowHasKey(row, name) ? GetValue(row, item.Column) : EvaluateExpression(aliased.Expression!, row);
    }

    /// <summary>The sort key for an ORDER BY ordinal over the select list or a wildcard source's output columns.</summary>
    private Func<Dictionary<string, object>, object?>? OrdinalOrderKey(
        int position, List<ColumnNode> columns, FromNode? from)
    {
        if (columns.Count > 0 && !columns.Any(static c => c.IsWildcard) && position <= columns.Count)
        {
            var column = columns[position - 1];
            if (column.Expression is not null)
            {
                return row => EvaluateExpression(column.Expression, row);
            }

            var sourceName = string.IsNullOrWhiteSpace(column.Name) ? column.Alias : column.Name;
            if (!string.IsNullOrWhiteSpace(sourceName))
            {
                return row => GetValue(row, new ColumnReferenceNode
                {
                    TableAlias = column.TableAlias,
                    ColumnName = sourceName,
                });
            }
        }

        if (from is not null && WildcardOutputNames(from) is { } names && position <= names.Count)
        {
            var ordinalName = names[position - 1];
            return row => GetValue(row, new ColumnReferenceNode { ColumnName = ordinalName });
        }

        return null;
    }

    /// <summary>The output column names of a wildcard source, for ORDER BY ordinal positions over source rows.</summary>
    private IReadOnlyList<string>? WildcardOutputNames(FromNode from)
    {
        if (from.ColumnAliases.Count > 0)
        {
            return from.ColumnAliases;
        }

        if (from.JsonTableFunction is not null)
        {
            // Issue #956: json_each and json_tree declare the same eight columns; OPENJSON declares the columns its
            // WITH clause names (issue #1029).
            return from.JsonTableColumnNames;
        }

        if (from.ValuesSubquery is { } values)
        {
            return AstExecutor.ValuesColumnNames(values, null);
        }

        if (from.Subquery is { } subquery)
        {
            return subquery.Columns.Any(static c => c.IsWildcard)
                ? null
                : subquery.Columns.ConvertAll(static c => c.Alias ?? c.Name);
        }

        if (_commonTables.TryGetValue(from.TableName, out var commonTable))
        {
            return commonTable.Columns;
        }

        return _tables.TryGetValue(from.TableName, out var table) ? table.Columns : null;
    }

    /// <summary>The sort key of an ORDER BY item: its expression's value (<c>LENGTH(name)</c>), else the column's.</summary>
    internal static Func<Dictionary<string, object>, object?> OrderKeySelector(OrderByItem item) =>
        item.Expression is { } expression && SqlScalarExpression.TryParse(expression, out var node)
            ? row => SqlScalarExpression.Evaluate(node, row)
            : row => GetValue(row, item.Column);

    private static List<Dictionary<string, object>> ApplyWindowing(
        List<Dictionary<string, object>> rows,
        int? offset,
        int? limit,
        bool withTies = false,
        IReadOnlyList<Func<Dictionary<string, object>, object?>>? orderKeys = null,
        double? limitPercent = null)
    {
        int start = offset is > 0 ? Math.Min(offset.Value, rows.Count) : 0;
        if (limit is not >= 0)
        {
            return [.. rows.Skip(start)];
        }

        // FETCH FIRST n PERCENT ROWS ONLY (the engine spelling T-SQL's TOP n PERCENT is rewritten to): the count is
        // read from the result set — ceiling(n × rows / 100), so 2 percent of ten rows is one row, as SQL Server's
        // "fractional values are rounded up to the next integer value".
        int take = limitPercent is { } percent
            ? (int)Math.Ceiling(percent * rows.Count / 100d)
            : limit.Value;
        int end = Math.Min(rows.Count, start + take);
        if (withTies && take > 0 && orderKeys is { Count: > 0 } && end > start && end < rows.Count)
        {
            var boundary = rows[end - 1];
            while (end < rows.Count && TiesWithBoundary(boundary, rows[end], orderKeys))
            {
                end++;
            }
        }

        return [.. rows.Skip(start).Take(end - start)];
    }

    private static bool TiesWithBoundary(
        Dictionary<string, object> boundary,
        Dictionary<string, object> candidate,
        IReadOnlyList<Func<Dictionary<string, object>, object?>> orderKeys) =>
        orderKeys.All(key => CompareValues(key(boundary), key(candidate)) == 0);

    private bool EvaluateCondition(ExpressionNode condition, Dictionary<string, object> row)
    {
        // Epic #989, step 1 follow-up: every shape the shared condition compiler covers is answered by it, not by the
        // AST evaluator. Subqueries and the AST-only extensions (quantified comparisons, tuple IN, JSON predicates,
        // the COLLATE wrapper) fail compilation and stay on the AST implementation below.
        if (TryEvaluateWithSharedCondition(condition, row, out var sharedResult))
        {
            return sharedResult;
        }

        return condition switch
        {
            BinaryExpressionNode binary => EvaluateBinaryExpression(binary, row),
            InExpressionNode inExpression => EvaluateInExpression(inExpression, row),
            SubqueryExpressionNode subqueryExpression => EvaluateSubqueryExpression(subqueryExpression, row),
            ColumnReferenceNode column => IsTruthy(GetValue(row, column)),
            LiteralNode literal => IsTruthy(literal.Value),
            // A value used as a condition (WHERE CASE … END, WHERE iif(…)) holds when it is a true number, as in SQLite.
            CaseExpressionNode or FunctionCallNode => IsTruthy(EvaluateExpression(condition, row)),
            _ => throw new NotSupportedException($"Expression type '{condition.GetType().Name}' is not supported in AST WHERE evaluation.")
        };
    }

    /// <summary>
    /// Renders an AST condition once and evaluates it with the engine's shared condition compiler. Returns false for
    /// subqueries and any shape the compiler does not cover, so the AST evaluator keeps those.
    /// </summary>
    private bool TryEvaluateWithSharedCondition(
        ExpressionNode condition,
        Dictionary<string, object> row,
        out bool result)
    {
        result = false;
        if (ContainsSubquery(condition))
        {
            return false;
        }

        if (!_sharedConditionCache.TryGetValue(condition, out var sql))
        {
            sql = null;
            try
            {
                if (SqlParser.AstToSql(condition) is { } rendered)
                {
                    sql = ParameterBinder.Bind(rendered, _parameters);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
            {
                sql = null;
            }

            _sharedConditionCache[condition] = sql;
        }

        if (sql is null)
        {
            return false;
        }

        try
        {
            return SqlScalarExpression.TryEvaluateAnyCondition(row, sql, out result, ColumnCollation ?? _defaultColumnCollation);
        }
        catch (InvalidOperationException)
        {
            result = false;
            return false;
        }
    }

    private static bool ContainsSubquery(ExpressionNode? node) => node switch
    {
        null => false,
        SubqueryExpressionNode => true,
        BinaryExpressionNode binary => ContainsSubquery(binary.Left) || ContainsSubquery(binary.Right),
        InExpressionNode inExpression => inExpression.Subquery is not null ||
            ContainsSubquery(inExpression.Expression) || inExpression.Values.Any(ContainsSubquery),
        CaseExpressionNode caseExpression => ContainsSubquery(caseExpression.Operand) ||
            caseExpression.Whens.Any(w => ContainsSubquery(w.Condition) || ContainsSubquery(w.Result)) ||
            ContainsSubquery(caseExpression.Else),
        FunctionCallNode call => call.Arguments.Any(ContainsSubquery),
        _ => false
    };

    /// <summary>
    /// Three-valued evaluation of a WHERE condition (<see langword="true"/>, <see langword="false"/>, or
    /// <see langword="null"/> for SQL's UNKNOWN). Only <c>NOT</c> needs it: its operand may be a predicate over a
    /// NULL — <c>NOT kind = 'r'</c> on a NULL row is UNKNOWN, so the row must not be returned, which negating the
    /// two-valued result would have done. <c>AND</c>/<c>OR</c>/comparisons/<c>IN</c> keep the two-valued rules the
    /// rest of the evaluator already applies.
    /// </summary>
    /// <param name="condition">The condition to evaluate.</param>
    /// <param name="row">The row to evaluate it against.</param>
    /// <returns><see langword="null"/> for UNKNOWN, otherwise the condition's truth value.</returns>
    private bool? EvaluateConditionTernary(ExpressionNode condition, Dictionary<string, object> row)
    {
        switch (condition)
        {
            case BinaryExpressionNode binary:
            {
                var op = binary.Operator.ToUpperInvariant();
                if (TrySplitQuantifiedOperator(op, out var quantifiedComparison, out var quantifiedQuantifier))
                {
                    return EvaluateQuantifiedComparison(binary, quantifiedComparison, quantifiedQuantifier, row);
                }

                if (op is "NOT")
                {
                    return binary.Left is null ? null : !EvaluateConditionTernary(binary.Left, row);
                }

                if (binary.Left is null || binary.Right is null)
                {
                    return null;
                }

                if (op is "AND")
                {
                    var left = EvaluateConditionTernary(binary.Left, row);
                    var right = EvaluateConditionTernary(binary.Right, row);
                    if (left == false || right == false)
                    {
                        return false;
                    }

                    return left is null || right is null ? null : true;
                }

                if (op is "OR")
                {
                    var left = EvaluateConditionTernary(binary.Left, row);
                    var right = EvaluateConditionTernary(binary.Right, row);
                    if (left == true || right == true)
                    {
                        return true;
                    }

                    return left is null || right is null ? null : false;
                }

                // The IS-predicates are never unknown: they are the way a statement tests for NULL.
                if (op is "IS NULL" or "IS NOT NULL" or "IS SOME" or "IS NOT SOME" or "IS NONE" or "IS NOT NONE"
                    or IsDistinctFrom or IsNotDistinctFrom
                    or IsTrueKeyword or IsNotTrueKeyword or IsFalseKeyword or IsNotFalseKeyword or IsUnknownKeyword or IsNotUnknownKeyword
                    || IsJsonPredicateOperator(op))
                {
                    return EvaluateBinaryExpression(binary, row);
                }

                if (op is not ("IS" or IsNot))
                {
                    var leftValue = EvaluateValue(binary.Left, row);
                    var rightValue = EvaluateValue(binary.Right, row);
                    if (leftValue is null or DBNull || rightValue is null or DBNull)
                    {
                        return null;
                    }
                }

                return EvaluateBinaryExpression(binary, row);
            }

            case InExpressionNode inExpression:
                return EvaluateInExpressionTernary(inExpression, row);

            case CaseExpressionNode or FunctionCallNode:
                return ValueAsCondition(condition, row);

            default:
                return EvaluateCondition(condition, row);
        }
    }

    /// <summary>A value used as a condition: UNKNOWN when it is NULL, else whether it is a true number.</summary>
    private bool? ValueAsCondition(ExpressionNode condition, Dictionary<string, object> row) =>
        EvaluateExpression(condition, row) is { } value and not DBNull ? IsTruthy(value) : null;

    private bool EvaluateSubqueryExpression(SubqueryExpressionNode subqueryExpression, Dictionary<string, object> outerRow)
    {
        // EXISTS(subquery) semantics: true when subquery yields at least one row.
        // Pass outer row so correlated predicates can resolve outer references.
        var subqueryRows = ExecuteSubquery(subqueryExpression.Query, outerRow);
        return subqueryRows.Count > 0;
    }

    private bool EvaluateBinaryExpression(BinaryExpressionNode binary, Dictionary<string, object> row)
    {
        var op = binary.Operator.ToUpperInvariant();
        if (TrySplitQuantifiedOperator(op, out var quantifiedComparison, out var quantifiedQuantifier))
        {
            return EvaluateQuantifiedComparison(binary, quantifiedComparison, quantifiedQuantifier, row) == true;
        }

        // Unary NOT (issue #685 row 2): modelled as a one-operand expression, so it is handled before the two-operand
        // guard below (which would otherwise read it as an unsupported comparison). SQL's three-valued logic applies:
        // NOT over UNKNOWN stays UNKNOWN and the row is not returned — the rule the legacy evaluator applies too
        // (issue #696: `WHERE NOT kind = @kind` used to keep the row whose `kind` is NULL).
        if (op is "NOT")
        {
            // NOT is true only when the operand is definitely false — unknown stays unknown, so the row is not returned.
            return binary.Left is not null && EvaluateConditionTernary(binary.Left, row) == false;
        }

        if (binary.Left is null || binary.Right is null)
        {
            return false;
        }

        if (op is "AND")
        {
            return EvaluateCondition(binary.Left, row) && EvaluateCondition(binary.Right, row);
        }

        if (op is "OR")
        {
            return EvaluateCondition(binary.Left, row) || EvaluateCondition(binary.Right, row);
        }

        var leftValue = EvaluateValue(binary.Left, row);
        var rightValue = EvaluateValue(binary.Right, row);
        bool noCase = IsNoCaseOperand(binary.Left) || IsNoCaseOperand(binary.Right);

        // Comparisons, IS / IS NOT and IS [NOT] DISTINCT FROM use SQLite's comparison rules with the operands'
        // affinities: a column converts numeric-looking text (id = '1' matches the integer 1), while two expressions
        // without affinity compare by storage class ('1' = 1 is false, 10 < '2' is true).
        if (op is "=" or "==" or "!=" or "<>" or ">" or ">=" or "<" or "<=" or "IS" or IsNot or IsDistinctFrom or IsNotDistinctFrom)
        {
            bool leftNull = leftValue is null or DBNull;
            bool rightNull = rightValue is null or DBNull;
            if (leftNull || rightNull)
            {
                return op switch
                {
                    "IS" => leftNull && rightNull,
                    IsNot => !(leftNull && rightNull),
                    IsDistinctFrom => leftNull != rightNull,
                    IsNotDistinctFrom => leftNull == rightNull,
                    _ => false,
                };
            }

            if (!SqlScalarExpression.TryCompareWithAffinity(
                leftValue, AffinityOf(binary.Left, leftValue), rightValue, AffinityOf(binary.Right, rightValue), noCase, out var c))
            {
                return false;
            }

            return op switch
            {
                "=" or "==" or "IS" or IsNotDistinctFrom => c == 0,
                "!=" or "<>" or IsNot or IsDistinctFrom => c != 0,
                ">" => c > 0,
                ">=" => c >= 0,
                "<" => c < 0,
                _ => c <= 0,
            };
        }

        // LIKE, GLOB or REGEXP with a NULL operand is UNKNOWN, and a WHERE keeps only true rows.
        if ((op is "LIKE" or "NOT LIKE" or "GLOB" or "NOT GLOB" or "REGEXP" or "NOT REGEXP" or SimilarTo or NotSimilarTo) &&
            (leftValue is null or DBNull || rightValue is null or DBNull))
        {
            return false;
        }

        if (op is SimilarTo or NotSimilarTo)
        {
            bool similar = SqlSimilarTo.IsMatch(
                SqlScalarExpression.ToText(leftValue), SqlScalarExpression.ToText(rightValue));
            return op == SimilarTo ? similar : !similar;
        }

        return op switch
        {
            "LIKE" => leftValue?.ToString() is string ls && rightValue?.ToString() is string rp && SqlLike(ls, rp),
            "NOT LIKE" => !(leftValue?.ToString() is string nls && rightValue?.ToString() is string nrp && SqlLike(nls, nrp)),
            "GLOB" => leftValue?.ToString() is string gs && rightValue?.ToString() is string gp && SqlGlob(gs, gp),
            "NOT GLOB" => !(leftValue?.ToString() is string ngs && rightValue?.ToString() is string ngp && SqlGlob(ngs, ngp)),
            "REGEXP" => leftValue?.ToString() is string rs && rightValue?.ToString() is string rpat && System.Text.RegularExpressions.Regex.IsMatch(rs, rpat, RegexOptions.None, TimeSpan.FromSeconds(1)),
            "NOT REGEXP" => !(leftValue?.ToString() is string nrs && rightValue?.ToString() is string nrpat && System.Text.RegularExpressions.Regex.IsMatch(nrs, nrpat, RegexOptions.None, TimeSpan.FromSeconds(1))),
            // The parser emits `IS NULL` / `IS NOT NULL` as operators of their own (ParseComparisonExpression), and a
            // searched-form CASE whose arm is `WHEN x IS NULL THEN …` reached this switch and threw
            // "Operator 'IS NULL' is not supported in AST WHERE evaluation" — found by CastleSoft's PR #693 tests.
            "IS NULL" => leftValue is null or DBNull,
            "IS NOT NULL" => leftValue is not null and not DBNull,
            "IS SOME" => leftValue is not null and not DBNull,
            "IS NOT SOME" => leftValue is null or DBNull,
            "IS NONE" => leftValue is null or DBNull,
            "IS NOT NONE" => leftValue is not null and not DBNull,
            // SQL standard / SQLite: x IS [NOT] TRUE | FALSE | UNKNOWN — never UNKNOWN.
            IsTrueKeyword => IsTruthPredicate(IsTrueKeyword, leftValue),
            IsNotTrueKeyword => IsTruthPredicate(IsNotTrueKeyword, leftValue),
            IsFalseKeyword => IsTruthPredicate(IsFalseKeyword, leftValue),
            IsNotFalseKeyword => IsTruthPredicate(IsNotFalseKeyword, leftValue),
            IsUnknownKeyword => IsTruthPredicate(IsUnknownKeyword, leftValue),
            IsNotUnknownKeyword => IsTruthPredicate(IsNotUnknownKeyword, leftValue),
            _ when IsJsonPredicateOperator(binary.Operator) => EvaluateIsJsonPredicate(binary.Operator, leftValue),
            _ => throw new NotSupportedException($"Operator '{binary.Operator}' is not supported in AST WHERE evaluation.")
        };
    }

    /// <summary>True when <paramref name="op"/> is a parsed <c>IS [NOT] JSON ...</c> predicate.</summary>
    /// <param name="op">The operator text the parser produced.</param>
    /// <returns>Whether the operator is a JSON predicate.</returns>
    private static bool IsJsonPredicateOperator(string op) =>
        op.StartsWith("IS JSON", StringComparison.Ordinal) || op.StartsWith("IS NOT JSON", StringComparison.Ordinal);

    /// <summary>
    /// SQL:2016 <c>x IS [NOT] JSON [VALUE|SCALAR|ARRAY|OBJECT] [WITH|WITHOUT UNIQUE KEYS]</c>. The predicate is never
    /// unknown: NULL and an empty string are simply not JSON, and a malformed document is not JSON either.
    /// </summary>
    /// <param name="op">The parsed predicate text (negation and modifiers included).</param>
    /// <param name="value">The value being tested.</param>
    /// <returns>True or false.</returns>
    internal static bool EvaluateIsJsonPredicate(string op, object? value)
    {
        bool isJson = IsJsonDocument(value, op);
        return op.StartsWith("IS NOT JSON", StringComparison.Ordinal) ? !isJson : isJson;
    }

    /// <summary>Whether <paramref name="value"/> is JSON of the shape and key rule <paramref name="op"/> names.</summary>
    /// <param name="value">The value being tested.</param>
    /// <param name="op">The parsed predicate text.</param>
    /// <returns>True when the value is JSON of that shape.</returns>
    private static bool IsJsonDocument(object? value, string op)
    {
        if (value is null or DBNull)
        {
            return false;
        }

        string text = value is JsonSqlFunctions.JsonText json ? json.Text : Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        if (text.Trim().Length == 0)
        {
            return false;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            return false;
        }

        using (document)
        {
            var root = document.RootElement;
            bool shape = true;
            if (op.Contains(" SCALAR", StringComparison.Ordinal))
            {
                shape = root.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null;
            }
            else if (op.Contains(" ARRAY", StringComparison.Ordinal))
            {
                shape = root.ValueKind == JsonValueKind.Array;
            }
            else if (op.Contains(" OBJECT", StringComparison.Ordinal))
            {
                shape = root.ValueKind == JsonValueKind.Object;
            }

            return shape && (!op.Contains(" WITH UNIQUE KEYS", StringComparison.Ordinal) || HasUniqueJsonKeys(root));
        }
    }

    /// <summary>Whether every object in <paramref name="element"/> has unique key names (the standard's UNIQUE KEYS).</summary>
    /// <param name="element">The JSON element to walk.</param>
    /// <returns>True when no object repeats a name.</returns>
    private static bool HasUniqueJsonKeys(System.Text.Json.JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    if (!names.Add(property.Name) || !HasUniqueJsonKeys(property.Value))
                    {
                        return false;
                    }
                }

                return true;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (!HasUniqueJsonKeys(item))
                    {
                        return false;
                    }
                }

                return true;
            default:
                return true;
        }
    }

    /// <summary>
    /// The comparison affinity of an AST operand: a column takes the affinity of its value, a COLLATE NOCASE wrapper
    /// its operand's, and any other expression — a literal, a computed value, a CAST, a function call — none.
    /// </summary>
    private static SqlScalarExpression.CompareAffinity AffinityOf(ExpressionNode? node, object? value)
    {
        if (node is ColumnReferenceNode)
        {
            return SqlScalarExpression.InferAffinityFromValue(value);
        }

        if (node is FunctionCallNode { FunctionName: var name } call &&
            name.Equals("NOCASE", StringComparison.OrdinalIgnoreCase) && call.Arguments.Count == 1)
        {
            return AffinityOf(call.Arguments[0], value);
        }

        return SqlScalarExpression.CompareAffinity.None;
    }

    /// <summary>Splits <c>"= ANY"</c>, <c>"&gt; ALL"</c> and the like into the comparison operator and the quantifier.</summary>
    private static bool TrySplitQuantifiedOperator(string op, out string comparison, out string quantifier)
    {
        comparison = string.Empty;
        quantifier = string.Empty;
        int space = op.IndexOf(' ', StringComparison.Ordinal);
        if (space <= 0)
        {
            return false;
        }

        var kind = op[(space + 1)..];
        if (kind is not ("ANY" or "ALL"))
        {
            return false;
        }

        var symbol = op[..space];
        if (symbol is not ("=" or "==" or "!=" or "<>" or "<" or "<=" or ">" or ">="))
        {
            return false;
        }

        comparison = symbol switch
        {
            "==" => "=",
            "<>" => "!=",
            _ => symbol,
        };
        quantifier = kind;
        return true;
    }

    /// <summary>
    /// ANSI SQL quantified comparison <c>x op ANY/SOME/ALL (SELECT …)</c> with SQL's three-valued logic: ANY is true
    /// when any comparison is true and false (or unknown with a NULL) otherwise; ALL is false when any comparison is
    /// false and true (or unknown with a NULL) otherwise; an empty subquery makes ANY false and ALL true.
    /// </summary>
    private bool? EvaluateQuantifiedComparison(
        BinaryExpressionNode binary, string comparisonOp, string quantifier, Dictionary<string, object> row)
    {
        if (binary.Left is null || binary.Right is not SubqueryExpressionNode subquery)
        {
            return null;
        }

        var leftValue = EvaluateValue(binary.Left, row);
        return EvaluateQuantifierOverRows(
            quantifier,
            comparisonOp,
            leftValue,
            AffinityOf(binary.Left, leftValue),
            ExecuteSubquery(subquery.Query, row));
    }

    private static bool? EvaluateQuantifierOverRows(
        string quantifier,
        string comparisonOp,
        object? leftValue,
        SqlScalarExpression.CompareAffinity leftAffinity,
        List<Dictionary<string, object>> subqueryRows)
    {
        bool unknown = false;
        foreach (var subRow in subqueryRows)
        {
            var candidate = subRow.Count == 0 ? null : subRow.Values.FirstOrDefault();
            var holds = CompareQuantifiedCandidate(leftValue, leftAffinity, candidate, comparisonOp);
            if (holds is null)
            {
                unknown = true;
                continue;
            }

            if (quantifier == "ANY")
            {
                if (holds.Value)
                {
                    return true;
                }
            }
            else if (!holds.Value)
            {
                return false;
            }
        }

        if (quantifier == "ANY")
        {
            return unknown ? null : false;
        }

        return unknown ? null : true;
    }

    private static bool? CompareQuantifiedCandidate(
        object? leftValue, SqlScalarExpression.CompareAffinity leftAffinity, object? candidate, string comparisonOp)
    {
        if (leftValue is null or DBNull || candidate is null or DBNull ||
            !SqlScalarExpression.TryCompareWithAffinity(
                leftValue, leftAffinity, candidate, SqlScalarExpression.CompareAffinity.None, false, out var comparison))
        {
            return null;
        }

        return comparisonOp switch
        {
            "=" => comparison == 0,
            "!=" => comparison != 0,
            "<" => comparison < 0,
            "<=" => comparison <= 0,
            ">" => comparison > 0,
            _ => comparison >= 0,
        };
    }

    /// <summary>
    /// ANSI SQL <c>UNIQUE (subquery)</c>: true when the subquery returns no two equal rows (NULL parts are not equal,
    /// as in a UNIQUE constraint); an empty or one-row result is unique.
    /// </summary>
    private bool? EvaluateUniquePredicate(SubqueryExpressionNode subquery, Dictionary<string, object> row)
    {
        var rows = ExecuteSubquery(subquery.Query, row);
        if (rows.Count < 2)
        {
            return true;
        }

        for (int i = 0; i < rows.Count; i++)
        {
            for (int j = i + 1; j < rows.Count; j++)
            {
                if (RowsEqual(rows[i], rows[j]))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool RowsEqual(Dictionary<string, object> left, Dictionary<string, object> right)
    {
        var leftValues = left.Values.ToList();
        var rightValues = right.Values.ToList();
        if (leftValues.Count != rightValues.Count)
        {
            return false;
        }

        for (int i = 0; i < leftValues.Count; i++)
        {
            if (!UniqueValuesEqual(leftValues[i], rightValues[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool UniqueValuesEqual(object? left, object? right)
    {
        if (left is null or DBNull || right is null or DBNull)
        {
            return false;
        }

        return SqlScalarExpression.TryCompare(left, right, out var comparison) && comparison == 0;
    }

    /// <summary>Whether a comparison operand is the parser's <c>COLLATE NOCASE</c> wrapper node.</summary>
    private static bool IsNoCaseOperand(ExpressionNode? node)
        => node is FunctionCallNode { FunctionName: var name } && name.Equals("NOCASE", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// SQL's <c>IS [NOT] TRUE | FALSE | UNKNOWN</c>: never UNKNOWN. Truth is SQLite's numeric truth (text converts by
    /// its numeric prefix, so <c>'1'</c> is true while <c>'x'</c> and <c>''</c> are false), NULL is UNKNOWN.
    /// </summary>
    private static bool IsTruthPredicate(string op, object? value)
    {
        bool isNull = value is null or DBNull;
        bool truthy = !isNull && SqlScalarExpression.ToReal(value) != 0d;
        return op switch
        {
            IsTrueKeyword => truthy,
            IsNotTrueKeyword => !truthy,
            IsFalseKeyword => !isNull && !truthy,
            IsNotFalseKeyword => isNull || truthy,
            IsUnknownKeyword => isNull,
            IsNotUnknownKeyword => !isNull,
            _ => false,
        };
    }

    /// <summary>
    /// ANSI SQL <c>IS [NOT] DISTINCT FROM</c>: NULL is treated as a value, so two NULLs are not distinct and a NULL
    /// against a value is distinct. The answer is always true or false, never UNKNOWN.
    /// </summary>
    private static bool ValuesDistinct(object? left, object? right) =>
        ValuesDistinct(left, SqlScalarExpression.CompareAffinity.None, right, SqlScalarExpression.CompareAffinity.None);

    private static bool ValuesDistinct(
        object? left, SqlScalarExpression.CompareAffinity leftAffinity,
        object? right, SqlScalarExpression.CompareAffinity rightAffinity)
    {
        bool leftNull = left is null or DBNull;
        bool rightNull = right is null or DBNull;
        if (leftNull || rightNull)
        {
            return leftNull != rightNull;
        }

        return SqlScalarExpression.TryCompareWithAffinity(left, leftAffinity, right, rightAffinity, false, out var comparison)
            ? comparison != 0
            : !Equals(left, right);
    }

    private bool EvaluateInExpression(InExpressionNode inExpr, Dictionary<string, object> row)
        => EvaluateInExpressionTernary(inExpr, row) == true;

    /// <summary>
    /// <c>x [NOT] IN (…)</c> with SQL's three-valued logic, as SQLite answers it: true when an item equals <c>x</c>;
    /// otherwise UNKNOWN when <c>x</c> is NULL or the list (or the subquery's column) holds a NULL; otherwise false.
    /// NOT IN negates that, and UNKNOWN stays UNKNOWN. It was two-valued: a NULL <c>x</c> was "no match", so
    /// <c>name NOT IN ('ab')</c> kept the row whose name is NULL, and <c>id NOT IN (1, NULL)</c> or
    /// <c>id NOT IN (SELECT tid …)</c> over a NULL tid kept the rows SQLite leaves out.
    /// </summary>
    private bool? EvaluateInExpressionTernary(InExpressionNode inExpr, Dictionary<string, object> row)
    {
        var testValue = inExpr.Expression is null ? null : EvaluateValue(inExpr.Expression, row);
        if (testValue is null or DBNull)
        {
            return null;
        }

        var values = new List<(object? Value, SqlScalarExpression.CompareAffinity Affinity)>();

        if (inExpr.Subquery is not null)
        {
            var subqueryRows = ExecuteSubquery(inExpr.Subquery, row);
            foreach (var subRow in subqueryRows)
            {
                if (subRow.Count == 0)
                {
                    continue;
                }

                values.Add((subRow.Values.FirstOrDefault(), SqlScalarExpression.CompareAffinity.None));
            }
        }
        else
        {
            foreach (var valueNode in inExpr.Values)
            {
                var value = EvaluateValue(valueNode, row);
                values.Add((value, AffinityOf(valueNode, value)));
            }
        }

        var testAffinity = AffinityOf(inExpr.Expression, testValue);
        bool? matched = false;
        foreach (var (value, affinity) in values)
        {
            if (value is null or DBNull)
            {
                matched = null;   // no match yet; unknown unless another item matches
            }
            else if (SqlScalarExpression.TryCompareWithAffinity(
                testValue, testAffinity, value, affinity, false, out var comparison) && comparison == 0)
            {
                matched = true;
                break;
            }
        }

        return inExpr.IsNot ? !matched : matched;
    }

    private object? EvaluateValue(ExpressionNode expression, Dictionary<string, object> row)
    {
        return expression switch
        {
            LiteralNode literal => literal.Value,
            ColumnReferenceNode column => GetValue(row, column),
            ParameterNode parameter => ResolveParameter(parameter.ParameterName),
            // A function operand is evaluated like a SELECT-list function; it used to be NULL, so
            // strftime('%Y', at) = '2026' matched no row on this path either.
            FunctionCallNode func => JsonSqlFunctions.Unwrap(EvaluateFunctionCallInRow(func, row)),
            // Arithmetic and concatenation in a comparison: id + 1 = 2, (id * 2) > 5.
            BinaryExpressionNode binary => EvaluateBinaryValueExpression(binary, row),
            // A window function in a WHERE is SQLite's "misuse of window function".
            WindowFunctionNode window => WindowValue(window, row),
            // CASE … END = 1 and id > (SELECT COUNT(*) …) in a condition were refused.
            CaseExpressionNode caseExpression => EvaluateCase(caseExpression, row),
            SubqueryExpressionNode subquery => EvaluateScalarSubquery(subquery, row),
            _ => throw new NotSupportedException($"Expression type '{expression.GetType().Name}' is not supported for value extraction.")
        };
    }

    private static object? GetValue(Dictionary<string, object> row, string columnName)
    {
        if (row.TryGetValue(columnName, out var exact))
        {
            return exact;
        }

        var match = row.FirstOrDefault(kv => kv.Key.EndsWith($".{columnName}", StringComparison.OrdinalIgnoreCase));
        return match.Equals(default(KeyValuePair<string, object>)) ? null : match.Value;
    }

    private static object? GetValue(Dictionary<string, object> row, ColumnReferenceNode column)
    {
        // CURRENT_TIMESTAMP, CURRENT_DATE and CURRENT_TIME reach here as columns; a row that has no such column means the
        // keyword (a WHERE or an expression on the AST path).
        if (string.IsNullOrWhiteSpace(column.TableAlias) && !SqlParser.RowHasKey(row, column.ColumnName) &&
            SqlParser.TryEvaluateCurrentTimeKeyword(column.ColumnName, out var keywordValue))
        {
            return keywordValue;
        }

        // SQLite reads a double-quoted name that no source has as a string literal.
        if (column.IsDoubleQuoted && string.IsNullOrWhiteSpace(column.TableAlias) &&
            !SqlParser.RowHasKey(row, column.ColumnName))
        {
            return column.ColumnName;
        }

        // Most specific first: alias-qualified key.
        if (!string.IsNullOrWhiteSpace(column.TableAlias))
        {
            var requestedAlias = column.TableAlias.Trim('`', '"', '[', ']');
            var requestedColumn = column.ColumnName.Trim('`', '"', '[', ']');
            var qualified = $"{requestedAlias}.{requestedColumn}";

            if (row.TryGetValue(qualified, out var qualifiedValue))
                return qualifiedValue;

            // Robust qualifier-aware fallback: allow exact alias match with normalized keys only.
            // Do NOT fall back to bare column keys for qualified requests (prevents cross-alias bleed).
            foreach (var (key, value) in row)
            {
                var dot = key.LastIndexOf('.');
                if (dot <= 0 || dot >= key.Length - 1)
                    continue;

                var keyAlias = key[..dot].Trim('`', '"', '[', ']');
                var keyColumn = key[(dot + 1)..].Trim('`', '"', '[', ']');

                if (string.Equals(keyAlias, requestedAlias, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(keyColumn, requestedColumn, StringComparison.OrdinalIgnoreCase))
                {
                    return value;
                }
            }

            return null;
        }

        // Unqualified resolution.
        return GetValue(row, column.ColumnName);
    }

    /// <summary>
    /// Orders two values as SQLite does with its default BINARY collation: NULL first, then numbers by value, then text
    /// by code point, then blobs. Text was compared without case (and judged equal first by a case-insensitive
    /// equality), so ORDER BY put 'p' before 'X', and MIN, MAX and the range comparisons on this path did the same. A
    /// number against text that reads as a number compares as numbers, as a column's numeric affinity does.
    /// </summary>
    private static int CompareValues(object? left, object? right)
    {
        left = left is DBNull ? null : left;
        right = right is DBNull ? null : right;
        if (left is null || right is null)
        {
            if (left is null)
                return right is null ? 0 : -1;

            return 1;
        }

        bool leftNumber = SqlParser.IsNumericTypeForComparison(left);
        bool rightNumber = SqlParser.IsNumericTypeForComparison(right);
        if (leftNumber && rightNumber)
        {
            return CompareNumbers(left, right);
        }

        if (leftNumber && right is string rightText && TryReadNumber(rightText, out var rightValue))
        {
            return CompareNumbers(left, rightValue);
        }

        if (rightNumber && left is string leftText && TryReadNumber(leftText, out var leftValue))
        {
            return CompareNumbers(leftValue, right);
        }

        int leftClass = ValueClass(left, leftNumber);
        int rightClass = ValueClass(right, rightNumber);
        if (leftClass != rightClass)
        {
            return leftClass.CompareTo(rightClass);
        }

        if (left is byte[] leftBlob && right is byte[] rightBlob)
        {
            return leftBlob.AsSpan().SequenceCompareTo(rightBlob);
        }

        if (left.GetType() == right.GetType() && left is IComparable comparable && left is not string)
        {
            return comparable.CompareTo(right);
        }

        return string.CompareOrdinal(
            Convert.ToString(left, CultureInfo.InvariantCulture),
            Convert.ToString(right, CultureInfo.InvariantCulture));

        static int ValueClass(object value, bool isNumber)
        {
            if (isNumber)
                return 1;

            return value is byte[] ? 3 : 2;
        }

        static bool TryReadNumber(string text, out double value) =>
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

        static int CompareNumbers(object a, object b)
        {
            if (a is not (double or float) && b is not (double or float))
            {
                try
                {
                    return Convert.ToDecimal(a, CultureInfo.InvariantCulture).CompareTo(Convert.ToDecimal(b, CultureInfo.InvariantCulture));
                }
                catch (OverflowException)
                {
                    // Out of decimal's range: compare as doubles below.
                }
            }

            return Convert.ToDouble(a, CultureInfo.InvariantCulture).CompareTo(Convert.ToDouble(b, CultureInfo.InvariantCulture));
        }
    }

    // Visitor pattern implementation stubs - all required by ISqlVisitor
    public List<Dictionary<string, object>> VisitSelect(SelectNode node) => ExecuteSelect(node);
    public List<Dictionary<string, object>> VisitInsert(InsertNode node) => ThrowUnsupportedAstVisitor(nameof(InsertNode));
    public List<Dictionary<string, object>> VisitUpdate(UpdateNode node) => ThrowUnsupportedAstVisitor(nameof(UpdateNode));
    public List<Dictionary<string, object>> VisitDelete(DeleteNode node) => ThrowUnsupportedAstVisitor(nameof(DeleteNode));
    public List<Dictionary<string, object>> VisitCreateTable(CreateTableNode node) => ThrowUnsupportedAstVisitor(nameof(CreateTableNode));
    public List<Dictionary<string, object>> VisitAlterTable(AlterTableNode node) => ThrowUnsupportedAstVisitor(nameof(AlterTableNode));
    public List<Dictionary<string, object>> VisitColumn(ColumnNode node) => ThrowUnsupportedAstVisitor(nameof(ColumnNode));
    public List<Dictionary<string, object>> VisitFrom(FromNode node) => ThrowUnsupportedAstVisitor(nameof(FromNode));
    public List<Dictionary<string, object>> VisitJoin(JoinNode node) => ThrowUnsupportedAstVisitor(nameof(JoinNode));
    public List<Dictionary<string, object>> VisitWhere(WhereNode node) => ThrowUnsupportedAstVisitor(nameof(WhereNode));
    public List<Dictionary<string, object>> VisitBinaryExpression(BinaryExpressionNode node) => ThrowUnsupportedAstVisitor(nameof(BinaryExpressionNode));
    public List<Dictionary<string, object>> VisitLiteral(LiteralNode node) => ThrowUnsupportedAstVisitor(nameof(LiteralNode));
    public List<Dictionary<string, object>> VisitColumnReference(ColumnReferenceNode node) => ThrowUnsupportedAstVisitor(nameof(ColumnReferenceNode));
    public List<Dictionary<string, object>> VisitParameter(ParameterNode node) => new List<Dictionary<string, object>>(); // Parameters are resolved during expression evaluation
    public List<Dictionary<string, object>> VisitInExpression(InExpressionNode node) => ThrowUnsupportedAstVisitor(nameof(InExpressionNode));
    public List<Dictionary<string, object>> VisitOrderBy(OrderByNode node) => ThrowUnsupportedAstVisitor(nameof(OrderByNode));
    public List<Dictionary<string, object>> VisitGroupBy(GroupByNode node) => ThrowUnsupportedAstVisitor(nameof(GroupByNode));
    public List<Dictionary<string, object>> VisitHaving(HavingNode node) => ThrowUnsupportedAstVisitor(nameof(HavingNode));
    public List<Dictionary<string, object>> VisitFunctionCall(FunctionCallNode node) => ThrowUnsupportedAstVisitor(nameof(FunctionCallNode));
    public List<Dictionary<string, object>> VisitGraphTraverse(GraphTraverseNode node) => ThrowUnsupportedAstVisitor(nameof(GraphTraverseNode));
    public List<Dictionary<string, object>> VisitSetOperation(SetOperationNode node) => ThrowUnsupportedAstVisitor(nameof(SetOperationNode));

    private static List<Dictionary<string, object>> ThrowUnsupportedAstVisitor(string nodeType) =>
        throw new NotSupportedException($"AST visitor for '{nodeType}' is not implemented in AstExecutor.");

    private static bool SqlGlob(string value, string pattern)
    {
        // One definition of GLOB, shared with the glob() function.
        return SqlGlobPattern.IsMatch(value, pattern);
    }

    private static bool SqlLike(string value, string pattern)
    {
        // One definition of LIKE, shared with the WHERE evaluators and the collation comparator.
        return SqlLikePattern.IsMatch(value, pattern);
    }

}


