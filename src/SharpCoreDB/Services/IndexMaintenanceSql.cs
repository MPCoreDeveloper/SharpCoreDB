// <copyright file="IndexMaintenanceSql.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;

/// <summary>
/// Reads the index maintenance statements that name an index and its table — T-SQL's <c>DROP INDEX ix ON table</c> and
/// <c>ALTER INDEX { ix | ALL } ON table { REBUILD | REORGANIZE | DISABLE | REENABLE | SET }</c> (issue #934). One reader
/// for both storage layouts, so the parser path and the single-file path accept and refuse the same text and word their
/// refusals the same way (the pattern <see cref="CreateIndexInclude"/> follows for the CREATE INDEX clauses).
/// </summary>
internal static class IndexMaintenanceSql
{
    /// <summary>The target that names every index of the table.</summary>
    internal const string AllTargets = "ALL";

    /// <summary>The action an <c>ALTER INDEX</c> statement names.</summary>
    internal enum AlterIndexAction
    {
        /// <summary>No action keyword the engine knows.</summary>
        Unknown,

        /// <summary><c>REBUILD</c> — accepted as a documented no-op.</summary>
        Rebuild,

        /// <summary><c>REORGANIZE</c> — accepted as a documented no-op.</summary>
        Reorganize,

        /// <summary><c>DISABLE</c> — refused: there is no disabled-index state.</summary>
        Disable,

        /// <summary><c>REENABLE</c> — refused: there is no disabled-index state.</summary>
        Reenable,

        /// <summary><c>SET ( … )</c> — refused: no index option is stored.</summary>
        Set,
    }

    /// <summary>The statement names a table the database does not have.</summary>
    internal static InvalidOperationException MissingTable(string tableName) => new($"Table {tableName} does not exist");

    /// <summary>The statement names an index the table does not have (a different table's index included).</summary>
    internal static InvalidOperationException MissingIndexOnTable(string indexName, string tableName) =>
        new($"Index {indexName} does not exist on table {tableName}");

    /// <summary>
    /// The refusal of an <c>ALTER INDEX</c> action the engine cannot honour: <c>DISABLE</c>, <c>REENABLE</c>, <c>SET</c>
    /// and anything unknown. Accepting one in silence would claim a guarantee the engine does not keep.
    /// </summary>
    internal static InvalidOperationException ActionNotSupported(AlterIndexAction action) => new(
        $"ALTER INDEX {ActionWord(action)} is not supported: the engine has no disabled-index state and stores no " +
        "index options; use ALTER INDEX ... REBUILD or REORGANIZE.");

    /// <summary>The keyword an action is named by.</summary>
    internal static string ActionWord(AlterIndexAction action) => action switch
    {
        AlterIndexAction.Rebuild => "REBUILD",
        AlterIndexAction.Reorganize => "REORGANIZE",
        AlterIndexAction.Disable => "DISABLE",
        AlterIndexAction.Reenable => "REENABLE",
        AlterIndexAction.Set => "SET",
        _ => "action",
    };

    /// <summary>
    /// Reads <c>DROP INDEX [IF EXISTS] index_name [ON table_name]</c>. <paramref name="onTable"/> is
    /// <see langword="null"/> when there is no <c>ON</c> clause (the SQLite/ANSI spelling, which drops the named index
    /// wherever it is declared).
    /// </summary>
    internal static bool TryReadDropIndex(string sql, out string indexName, out bool ifExists, out string? onTable)
    {
        indexName = string.Empty;
        ifExists = false;
        onTable = null;
        var text = sql.AsSpan();
        if (!SqlIdentifierScanner.TrySkipKeyword(text, 0, "DROP", out int cursor)
            || !SqlIdentifierScanner.TrySkipKeyword(text, cursor, "INDEX", out cursor))
        {
            return false;
        }

        if (SqlIdentifierScanner.TrySkipKeyword(text, cursor, "IF", out int afterIf))
        {
            if (!SqlIdentifierScanner.TrySkipKeyword(text, afterIf, "EXISTS", out int afterExists))
            {
                return false;
            }

            ifExists = true;
            cursor = afterExists;
        }

        if (!TryReadIdentifier(text, cursor, out indexName, out cursor))
        {
            return false;
        }

        if (SqlIdentifierScanner.TrySkipKeyword(text, cursor, "ON", out int afterOn))
        {
            if (!TryReadIdentifier(text, afterOn, out var tableName, out _))
            {
                return false;
            }

            onTable = tableName;
        }

        return true;
    }

    /// <summary>Reads <c>ALTER INDEX { index_name | ALL } ON table_name action</c>.</summary>
    internal static bool TryReadAlterIndex(
        string sql, out string indexTarget, out string tableName, out AlterIndexAction action)
    {
        indexTarget = string.Empty;
        tableName = string.Empty;
        action = AlterIndexAction.Unknown;
        var text = sql.AsSpan();
        if (!SqlIdentifierScanner.TrySkipKeyword(text, 0, "ALTER", out int cursor)
            || !SqlIdentifierScanner.TrySkipKeyword(text, cursor, "INDEX", out cursor))
        {
            return false;
        }

        if (SqlIdentifierScanner.TrySkipKeyword(text, cursor, AllTargets, out int afterAll))
        {
            indexTarget = AllTargets;
            cursor = afterAll;
        }
        else if (!TryReadIdentifier(text, cursor, out indexTarget, out cursor))
        {
            return false;
        }

        if (!SqlIdentifierScanner.TrySkipKeyword(text, cursor, "ON", out int afterOn)
            || !TryReadIdentifier(text, afterOn, out tableName, out cursor))
        {
            return false;
        }

        action = ReadAction(text, cursor);
        return true;
    }

    /// <summary>
    /// Applies <c>ALTER INDEX …</c>: the table and named index must exist; <c>REBUILD</c>/<c>REORGANIZE</c> rebuild
    /// the requested index or all indexes of the table through the table's maintenance rebuild hook, and every other
    /// action is refused by name.
    /// </summary>
    internal static void ApplyAlterIndex(string sql, Func<string, ITable?> findTable)
    {
        if (!TryReadAlterIndex(sql, out var indexTarget, out var tableName, out var action))
        {
            throw new InvalidOperationException($"Invalid ALTER INDEX syntax: {sql}");
        }

        var table = findTable(tableName) ?? throw MissingTable(tableName);
        if (action is not (AlterIndexAction.Rebuild or AlterIndexAction.Reorganize))
        {
            throw ActionNotSupported(action);
        }

        var indexes = IndexCatalog.DescribeWithKey(table);
        var rebuildAll = string.Equals(indexTarget, AllTargets, StringComparison.OrdinalIgnoreCase);
        if (!rebuildAll &&
            !indexes.Any(index => string.Equals(index.IndexName, indexTarget, StringComparison.OrdinalIgnoreCase)))
        {
            throw MissingIndexOnTable(indexTarget, tableName);
        }

        foreach (var index in indexes)
        {
            if (!rebuildAll && !string.Equals(index.IndexName, indexTarget, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            _ = index.IsPrimaryKey
                ? table.RebuildIndexForMaintenance("__PRIMARY_KEY__")
                : table.RebuildIndexForMaintenance(index.IndexName);
        }
    }

    private static AlterIndexAction ReadAction(ReadOnlySpan<char> text, int cursor)
    {
        if (SqlIdentifierScanner.TrySkipKeyword(text, cursor, "REBUILD", out _))
        {
            return AlterIndexAction.Rebuild;
        }

        if (SqlIdentifierScanner.TrySkipKeyword(text, cursor, "REORGANIZE", out _))
        {
            return AlterIndexAction.Reorganize;
        }

        if (SqlIdentifierScanner.TrySkipKeyword(text, cursor, "DISABLE", out _))
        {
            return AlterIndexAction.Disable;
        }

        if (SqlIdentifierScanner.TrySkipKeyword(text, cursor, "REENABLE", out _))
        {
            return AlterIndexAction.Reenable;
        }

        return SqlIdentifierScanner.TrySkipKeyword(text, cursor, "SET", out _)
            ? AlterIndexAction.Set
            : AlterIndexAction.Unknown;
    }

    private static bool TryReadIdentifier(ReadOnlySpan<char> text, int index, out string name, out int end)
    {
        name = string.Empty;
        if (!SqlIdentifierScanner.TryReadIdentifier(text, index, out int start, out int tokenEnd))
        {
            end = 0;
            return false;
        }

        end = tokenEnd;
        name = SqlIdentifierScanner.IdentifierText(text[start..end]);
        return name.Length > 0;
    }
}
