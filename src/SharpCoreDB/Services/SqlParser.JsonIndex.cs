// <copyright file="SqlParser.JsonIndex.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Linq;
using SharpCoreDB.Interfaces;

/// <summary>
/// SqlParser partial: the JSON path index DDL of SQL/JSON tier 4 (issue #957) —
/// <c>CREATE JSON INDEX [IF NOT EXISTS] name ON table(column) FOR ('$.path')</c>, the statement SQL Server 2025 adds
/// and EF Core 11 emits for <c>HasIndex("Contact.Address.City")</c> over a <c>ToJson()</c> complex property.
/// <para>
/// The declaration is an ordinary catalogue definition of kind <see cref="PersistedIndexDto.JsonKind"/>: it is
/// persisted with the table's index definitions on both storage layouts, reported by
/// <c>information_schema.indexes</c> (<c>index_type = 'JSON'</c>), dropped by <c>DROP INDEX</c> and replayed by the
/// load path. Everything this statement cannot answer is refused by name, and nothing is registered then.
/// </para>
/// </summary>
public partial class SqlParser
{
    /// <summary>The shape error of a malformed <c>CREATE JSON INDEX</c>.</summary>
    private const string CreateJsonIndexShape =
        "CREATE JSON INDEX requires: CREATE JSON INDEX [IF NOT EXISTS] name ON table(column) FOR ('$.path')";

    /// <summary>
    /// Executes <c>CREATE JSON INDEX [IF NOT EXISTS] name ON table(column) FOR ('$.path')</c> (issue #957).
    /// </summary>
    /// <param name="sql">The statement text.</param>
    /// <param name="parts">The statement split into words.</param>
    /// <param name="wal">The write-ahead log, when one is attached.</param>
    private void ExecuteCreateJsonIndex(string sql, string[] parts, IWAL? wal)
    {
        if (this.isReadOnly)
        {
            throw new ReadOnlyDatabaseException("Cannot create json index in readonly mode");
        }

        EnsureMvccDdlExclusive("CREATE JSON INDEX");

        var (indexName, tableName, columnName, path, ifNotExists) = ParseCreateJsonIndex(sql);
        if (!this.tables.TryGetValue(tableName, out var table))
        {
            throw new InvalidOperationException($"Table {tableName} does not exist");
        }

        if (!table.Columns.Contains(columnName, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Column '{columnName}' does not exist in table '{tableName}'");
        }

        // IF NOT EXISTS and the name is already declared: nothing to register and no error, as CREATE INDEX does.
        if (ifNotExists && HasDeclaredIndexName(table, indexName))
        {
            return;
        }

        var previousDefinition = table.RegisteredIndexDefinitions.FirstOrDefault(
            existing => string.Equals(existing.Name, indexName, StringComparison.OrdinalIgnoreCase));

        table.RegisterIndexDefinition(new PersistedIndexDto
        {
            Name = indexName,
            Columns = [columnName],
            Kind = PersistedIndexDto.JsonKind,
            Path = path,
            IsUnique = false,
            Sql = sql,
        });

        // Issue #974 follow-up (D1): a CREATE JSON INDEX inside an open transaction joins it — ROLLBACK drops the
        // index again (or puts back the declaration it replaced), as SQLite undoes it.
        if (this.Database is { IsBatchUpdateActive: true } createIndexTransaction)
        {
            DdlTransactionLog.For(createIndexTransaction).Record(undo: () =>
            {
                table.RemoveIndexDefinition(indexName);
                if (previousDefinition is not null)
                {
                    table.RegisterIndexDefinition(previousDefinition);
                }
            });
        }

        wal?.Log(sql);
    }

    /// <summary>
    /// Reads <c>CREATE JSON INDEX [IF NOT EXISTS] name ON table(column) FOR ('$.path')</c> — the one reader both storage
    /// layouts use, so the directory parser and the single-file DDL accept and refuse the same statements with the same
    /// messages (issue #957). Nothing is registered here.
    /// </summary>
    /// <param name="sql">The statement text.</param>
    /// <returns>The index name, table, column, path and whether <c>IF NOT EXISTS</c> was written.</returns>
    /// <exception cref="InvalidOperationException">The statement is not of this shape, or its path is not indexable.</exception>
    internal static (string IndexName, string TableName, string ColumnName, string Path, bool IfNotExists) ParseCreateJsonIndex(string sql)
    {
        var text = sql.AsSpan();
        if (!SqlIdentifierScanner.TrySkipKeyword(text, 0, SqlConstants.CREATE, out int cursor) ||
            !SqlIdentifierScanner.TrySkipKeyword(text, cursor, "JSON", out cursor))
        {
            throw new InvalidOperationException(CreateJsonIndexShape);
        }

        // CREATE UNIQUE JSON INDEX: refused by name rather than read as CREATE UNIQUE INDEX with junk after it. A JSON
        // path index answers a lookup over a path; it never constrains the rows.
        if (SqlIdentifierScanner.TrySkipKeyword(text, cursor, "UNIQUE", out _))
        {
            throw new InvalidOperationException(
                "CREATE UNIQUE JSON INDEX is not supported: a JSON path index accelerates a path lookup and cannot be unique");
        }

        if (!SqlIdentifierScanner.TrySkipKeyword(text, cursor, IndexKeyword, out cursor))
        {
            throw new InvalidOperationException(CreateJsonIndexShape);
        }

        var ifNotExists = TrySkipKeywordSequence(text, cursor, ["IF", "NOT", ExistsKeyword], out int afterIfNotExists);
        if (ifNotExists)
        {
            cursor = afterIfNotExists;
        }

        if (!TryReadDdlIdentifier(text, cursor, out var indexName, out cursor) ||
            !SqlIdentifierScanner.TrySkipKeyword(text, cursor, "ON", out cursor) ||
            !TryReadDdlIdentifier(text, cursor, out var tableName, out cursor))
        {
            throw new InvalidOperationException(CreateJsonIndexShape);
        }

        // table(column): the column identifier in parentheses, unquoted, like CREATE VECTOR INDEX.
        var openParen = SqlIdentifierScanner.SkipWhitespace(text, cursor);
        int closeParen;
        if (openParen >= text.Length || text[openParen] != '(' ||
            !TryReadDdlIdentifier(text, openParen + 1, out var columnName, out int afterColumn) ||
            (closeParen = SqlIdentifierScanner.SkipWhitespace(text, afterColumn)) >= text.Length ||
            text[closeParen] != ')')
        {
            throw new InvalidOperationException(CreateJsonIndexShape);
        }

        var path = ReadJsonIndexPath(text, closeParen + 1, indexName);
        ValidateJsonIndexPath(path);
        return (indexName, tableName, columnName, path, ifNotExists);
    }

    /// <summary>
    /// Reads the <c>FOR ('$.path')</c> clause that follows the indexed column. EF Core's SQL Server generator writes the
    /// path as a Unicode literal (<c>FOR (N'$.Address.City')</c>), so the <c>N</c> prefix is accepted; a second path in
    /// the list, and any other trailing clause, is refused by name.
    /// </summary>
    /// <param name="text">The statement text.</param>
    /// <param name="cursor">The index just past the column list's closing parenthesis.</param>
    /// <param name="indexName">The index name, for the messages.</param>
    /// <returns>The path exactly as the literal wrote it.</returns>
    /// <exception cref="InvalidOperationException">The clause is missing, unreadable, carries several paths or is followed by anything else.</exception>
    private static string ReadJsonIndexPath(ReadOnlySpan<char> text, int cursor, string indexName)
    {
        if (!SqlIdentifierScanner.TrySkipKeyword(text, cursor, "FOR", out cursor))
        {
            throw new InvalidOperationException(
                $"CREATE JSON INDEX {indexName} requires FOR ('$.path'): {CreateJsonIndexShape}");
        }

        int open = SqlIdentifierScanner.SkipWhitespace(text, cursor);
        if (open >= text.Length || text[open] != '(')
        {
            throw new InvalidOperationException(
                $"CREATE JSON INDEX {indexName} requires FOR ('$.path'): {CreateJsonIndexShape}");
        }

        int quote = SqlIdentifierScanner.SkipWhitespace(text, open + 1);

        // T-SQL's Unicode literal: N'…' (also the lower-case n, as some generators write it).
        if (quote + 1 < text.Length && (text[quote] is 'N' or 'n') && text[quote + 1] == '\'')
        {
            quote++;
        }

        if (quote >= text.Length || text[quote] != '\'')
        {
            throw new InvalidOperationException(
                $"CREATE JSON INDEX {indexName} requires a string literal path after FOR ('$.path')");
        }

        int closing = SqlLiteralScanner.FindClosingQuote(text, quote, out bool doubled);
        if (closing < 0)
        {
            throw new InvalidOperationException($"CREATE JSON INDEX {indexName} has an unterminated path literal");
        }

        var path = new string(text[(quote + 1)..closing]);
        if (doubled)
        {
            path = path.Replace("''", "'", StringComparison.Ordinal);
        }

        int close = SqlIdentifierScanner.SkipWhitespace(text, closing + 1);
        if (close >= text.Length || text[close] != ')')
        {
            throw new InvalidOperationException(
                $"CREATE JSON INDEX {indexName} takes one path per index: a composite JSON index over several paths is not supported");
        }

        var tail = text[(close + 1)..].Trim().TrimEnd(';').Trim();
        if (tail.Length > 0)
        {
            throw new InvalidOperationException(
                $"CREATE JSON INDEX {indexName} does not support '{tail}' after its FOR clause: options, INCLUDE and WHERE are not supported on a JSON path index");
        }

        return path;
    }

    /// <summary>
    /// Validates the declared path: it must be a JSON path the tier-0 evaluator can read (its own error message is
    /// carried), and one that selects at most one element — a wildcard path names several elements and has no single
    /// value to index.
    /// </summary>
    /// <param name="path">The declared path.</param>
    /// <exception cref="InvalidOperationException">The path is not a JSON path, or is not single-valued.</exception>
    private static void ValidateJsonIndexPath(string path)
    {
        string canonical;
        try
        {
            canonical = JsonSqlFunctions.CanonicalizePath(path);
        }
        catch (InvalidOperationException exception)
        {
            throw new InvalidOperationException(
                $"CREATE JSON INDEX path '{path}' is not a JSON path: {exception.Message}", exception);
        }

        if (!JsonSqlFunctions.IsSingleValuedPath(canonical))
        {
            throw new InvalidOperationException(
                $"CREATE JSON INDEX path '{path}' selects more than one element: a JSON path index requires a path that selects at most one element");
        }
    }
}
