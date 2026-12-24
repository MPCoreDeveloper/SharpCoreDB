// <copyright file="SqlViewColumns.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;
using SharpCoreDB.DataStructures;

/// <summary>
/// Derives a view's columns from its defining <c>SELECT</c>, so a metadata consumer can list a view's shape
/// without executing it (issue #570: the object explorer only listed tables, and a view had no columns anywhere in
/// the client contract).
/// <para>
/// The projection is read statically — the query is never run — and only what can be answered honestly is
/// answered: <c>*</c> and <c>alias.*</c> expand to the base table's columns, a plain column keeps its base type,
/// and an expression keeps the alias it was given (or its own text, as SQLite names an unaliased expression). A
/// column whose type cannot be derived is reported as <see cref="DataType.String"/>, which is what this engine does
/// for an unknown declared type; nullability is reported as nullable because a view cannot constrain it.
/// </para>
/// </summary>
internal static class SqlViewColumns
{
    /// <summary>Upper bound on derived columns, so a pathological projection cannot exhaust memory.</summary>
    private const int MaxColumns = 4096;
    private const string SelectKeyword = "SELECT";

    /// <summary>
    /// Describes a view's columns.
    /// </summary>
    /// <param name="viewName">The view name the columns belong to.</param>
    /// <param name="selectQuery">The view's defining <c>SELECT</c>.</param>
    /// <param name="resolveTableColumns">Resolves a base table's columns; returns an empty list for an unknown table.</param>
    /// <returns>One record per derived column, in projection order; empty when the definition cannot be read.</returns>
    internal static IReadOnlyList<ColumnInfo> Describe(
        string viewName,
        string? selectQuery,
        Func<string, IReadOnlyList<ColumnInfo>> resolveTableColumns,
        IReadOnlyList<string>? declaredColumns = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(viewName);
        ArgumentNullException.ThrowIfNull(resolveTableColumns);

        var query = (selectQuery ?? string.Empty).Trim().TrimEnd(';');
        if (!query.StartsWith(SelectKeyword, StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        int fromIndex = FindTopLevelKeyword(query, "FROM", SelectKeyword.Length);
        var projection = fromIndex < 0 ? query[SelectKeyword.Length..] : query[SelectKeyword.Length..fromIndex];
        projection = StripSetQuantifier(projection.Trim());
        if (projection.Length == 0)
        {
            return [];
        }

        var source = fromIndex < 0 ? null : ReadSourceTable(query[(fromIndex + "FROM".Length)..]);
        var sourceColumns = source is null ? [] : ResolveSourceColumns(source, resolveTableColumns);

        List<ColumnInfo> columns = [];
        foreach (var item in SplitTopLevel(projection, ','))
        {
            AddProjection(columns, viewName, item.Trim(), source, sourceColumns);
            if (columns.Count >= MaxColumns)
            {
                break;
            }
        }

        if (declaredColumns is { Count: > 0 })
        {
            for (int i = 0; i < columns.Count && i < declaredColumns.Count; i++)
            {
                columns[i] = columns[i] with { Name = declaredColumns[i] };
            }
        }

        return columns;
    }

    private static void AddProjection(
        List<ColumnInfo> columns,
        string viewName,
        string item,
        string? source,
        IReadOnlyList<ColumnInfo> sourceColumns)
    {
        if (item.Length == 0)
        {
            return;
        }

        if (item == "*")
        {
            AppendAll(columns, viewName, sourceColumns);
            return;
        }

        var (expression, alias) = SplitAlias(item);
        expression = expression.Trim();
        if (expression.Length == 0)
        {
            return;
        }

        if (expression.EndsWith(".*", StringComparison.Ordinal))
        {
            // `SELECT t.*` — expand only when the qualifier names the base table.
            var qualifier = QualifiedName.Normalize(expression[..^2].Trim());
            if (source is not null &&
                (qualifier.Equals(source, StringComparison.OrdinalIgnoreCase) ||
                 qualifier.Equals(LocalName(source), StringComparison.OrdinalIgnoreCase)))
            {
                AppendAll(columns, viewName, sourceColumns);
            }

            return;
        }

        var name = alias ?? Unqualify(expression);
        if (name.Length == 0)
        {
            return;
        }

        columns.Add(new ColumnInfo
        {
            Table = viewName,
            Name = name,
            DataType = ResolveType(expression, sourceColumns).ToString(),
            Ordinal = columns.Count,
        });
    }

    private static void AppendAll(List<ColumnInfo> columns, string viewName, IReadOnlyList<ColumnInfo> sourceColumns)
    {
        foreach (var column in sourceColumns)
        {
            columns.Add(new ColumnInfo
            {
                Table = viewName,
                Name = column.Name,
                DataType = column.DataType,
                Ordinal = columns.Count,
            });
        }
    }

    /// <summary>
    /// Resolves a projection expression's engine type: a plain (optionally qualified) base column keeps its type,
    /// everything else is <see cref="DataType.String"/>, which is what an unknown type means in this engine.
    /// </summary>
    private static DataType ResolveType(string expression, IReadOnlyList<ColumnInfo> sourceColumns)
    {
        var candidate = Unqualify(expression);
        if (!IsIdentifier(candidate))
        {
            return DataType.String;
        }

        foreach (var column in sourceColumns)
        {
            if (column.Name.Equals(candidate, StringComparison.OrdinalIgnoreCase) &&
                Enum.TryParse<DataType>(column.DataType, ignoreCase: true, out var type))
            {
                return type;
            }
        }

        return DataType.String;
    }

    /// <summary>Splits <c>expr AS alias</c> and the implicit <c>expr alias</c> form.</summary>
    /// <param name="item">One projection item.</param>
    /// <returns>The expression and the alias, when the item declares one.</returns>
    private static (string Expression, string? Alias) SplitAlias(string item)
    {
        int asIndex = FindLastTopLevelKeyword(item, "AS");
        if (asIndex > 0)
        {
            var explicitAlias = Unquote(item[(asIndex + "AS".Length)..].Trim());
            return (item[..asIndex].Trim(), explicitAlias.Length == 0 ? null : explicitAlias);
        }

        // Implicit alias: the last whitespace-separated token, when the text before it does not end in an operator.
        int end = item.Length - 1;
        while (end >= 0 && char.IsWhiteSpace(item[end]))
        {
            end--;
        }

        int start = end;
        while (start >= 0 && !char.IsWhiteSpace(item[start]))
        {
            start--;
        }

        if (start < 0)
        {
            return (item, null);
        }

        var candidate = Unquote(item[(start + 1)..(end + 1)]);
        var remainder = item[..start].TrimEnd();

        if (remainder.Length == 0 || IsOperatorTail(remainder) || !IsIdentifier(candidate))
        {
            return (item, null);
        }

        return (remainder, candidate);
    }

    private static bool IsOperatorTail(string remainder)
    {
        char last = remainder[^1];
        return last is '+' or '-' or '*' or '/' or '%' or '=' or '<' or '>' or '|' or '&' or ',' or '(' or '.' or '~';
    }

    /// <summary>
    /// Reads the base object of a <c>FROM</c> clause as the flat name it is registered under: <c>sales.orders</c>,
    /// <c>"sales"."orders"</c> and <c>[sales].[orders]</c> all read <c>sales.orders</c>. <c>null</c> for a subquery.
    /// </summary>
    private static string? ReadSourceTable(string fromClause)
    {
        var text = fromClause.TrimStart();
        if (text.Length == 0 || text[0] == '(')
        {
            return null;
        }

        var parts = new List<QualifiedName.NamePart>(2);
        return QualifiedName.ReadParts(text, 0, parts) == 0 ? null : QualifiedName.Join(parts, parts.Count);
    }

    /// <summary>
    /// The columns of the base object a view reads: a schema-qualified table (<c>sales.orders</c>) is registered under
    /// its qualified name, and <c>public.customers</c> under its local name, so the qualified name is tried first.
    /// </summary>
    private static IReadOnlyList<ColumnInfo> ResolveSourceColumns(
        string source, Func<string, IReadOnlyList<ColumnInfo>> resolveTableColumns)
    {
        var columns = resolveTableColumns(source);
        return columns.Count == 0 && source.Contains('.', StringComparison.Ordinal)
            ? resolveTableColumns(LocalName(source))
            : columns;
    }

    /// <summary>The last part of a flat name: <c>orders</c> for <c>sales.orders</c>.</summary>
    private static string LocalName(string name) => name[(name.LastIndexOf('.') + 1)..];

    /// <summary>Drops a leading <c>DISTINCT</c>/<c>ALL</c> set quantifier.</summary>
    private static string StripSetQuantifier(string projection)
    {
        foreach (var quantifier in new[] { "DISTINCT", "ALL" })
        {
            if (projection.StartsWith(quantifier, StringComparison.OrdinalIgnoreCase) &&
                projection.Length > quantifier.Length &&
                char.IsWhiteSpace(projection[quantifier.Length]))
            {
                return projection[quantifier.Length..].TrimStart();
            }
        }

        return projection;
    }

    /// <summary>Removes the qualifier and the quoting from a column reference: <c>t."Col"</c> → <c>Col</c>.</summary>
    private static string Unqualify(string expression)
    {
        var text = expression.Trim();
        int lastDot = LastTopLevelDot(text);
        if (lastDot >= 0)
        {
            text = text[(lastDot + 1)..].Trim();
        }

        return Unquote(text);
    }

    private static string Unquote(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length < 2)
        {
            return trimmed;
        }

        char first = trimmed[0];
        char last = trimmed[^1];
        bool isQuoted = (first is '"' or '`' or '\'' && last == first) || (first == '[' && last == ']');
        return isQuoted ? trimmed[1..^1] : trimmed;
    }

    private static bool IsIdentifier(string text)
    {
        if (text.Length == 0 || (!char.IsLetter(text[0]) && text[0] != '_'))
        {
            return false;
        }

        return text.All(c => char.IsLetterOrDigit(c) || c == '_' || c == '$');
    }

    private static int LastTopLevelDot(string text)
    {
        int depth = 0;
        int found = -1;
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c is '\'' or '"' or '`' or '[')
            {
                i = SkipQuoted(text, i) + 1;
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
            else if (c == '.' && depth == 0)
            {
                found = i;
            }

            i++;
        }

        return found;
    }

    private static int FindTopLevelKeyword(string text, string keyword, int start)
    {
        int i = start;
        while (i < text.Length)
        {
            char c = text[i];
            if (c is '\'' or '"' or '`' or '[')
            {
                i = SkipQuoted(text, i) + 1;
                continue;
            }

            if (c == '(')
            {
                i = SkipParenthesised(text, i) + 1;
                continue;
            }

            if (IsKeywordAt(text, keyword, i))
            {
                return i;
            }

            i++;
        }

        return -1;
    }

    private static int FindLastTopLevelKeyword(string text, string keyword)
    {
        int found = -1;
        int index = FindTopLevelKeyword(text, keyword, 0);
        while (index >= 0)
        {
            found = index;
            index = FindTopLevelKeyword(text, keyword, index + keyword.Length);
        }

        return found;
    }

    private static bool IsKeywordAt(string text, string keyword, int index)
    {
        if (index + keyword.Length > text.Length ||
            !text.AsSpan(index, keyword.Length).Equals(keyword, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        bool startsWord = index == 0 || !IsWordChar(text[index - 1]);
        int after = index + keyword.Length;
        bool endsWord = after >= text.Length || !IsWordChar(text[after]);
        return startsWord && endsWord;
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static int SkipQuoted(string text, int start)
    {
        char open = text[start];
        char close = open == '[' ? ']' : open;
        int i = start + 1;
        while (i < text.Length)
        {
            if (text[i] != close)
            {
                i++;
                continue;
            }

            // A doubled quote is an escaped quote, not the end of the literal.
            if (i + 1 < text.Length && text[i + 1] == close)
            {
                i += 2;
                continue;
            }

            return i;
        }

        return text.Length - 1;
    }

    private static int SkipParenthesised(string text, int start)
    {
        int depth = 0;
        int i = start;
        while (i < text.Length)
        {
            char c = text[i];
            if (c is '\'' or '"' or '`' or '[')
            {
                i = SkipQuoted(text, i) + 1;
                continue;
            }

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

        return text.Length - 1;
    }

    private static List<string> SplitTopLevel(string text, char separator)
    {
        List<string> parts = [];
        int start = 0;
        int depth = 0;

        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c is '\'' or '"' or '`' or '[')
            {
                i = SkipQuoted(text, i) + 1;
                continue;
            }

            if (c == '(')
            {
                depth++;
                i++;
                continue;
            }

            if (c == ')')
            {
                depth--;
                i++;
                continue;
            }

            if (c == separator && depth == 0)
            {
                parts.Add(text[start..i]);
                start = i + 1;
            }

            i++;
        }

        parts.Add(text[start..]);
        return parts;
    }
}
