// <copyright file="SqlProjection.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Server.Core;

using SharpCoreDB.Interfaces;

/// <summary>
/// Best-effort resolution of a SELECT projection (column names and types) without executing the query, so the
/// gRPC path can emit proper column metadata even for a zero-row result set (issue #554) and real column types
/// instead of reporting every column as <c>String</c> (issue #556).
/// </summary>
public static class SqlProjection
{
    /// <summary>A resolved projection: output column names and the primary FROM table (when determinable).</summary>
    /// <param name="Names">Output column names, in ordinal order.</param>
    /// <param name="Table">The primary FROM table, or <c>null</c> for shapes we do not expand.</param>
    public sealed record Resolved(IReadOnlyList<string> Names, string? Table);

    /// <summary>Parses the projection of a SELECT statement.</summary>
    /// <param name="sql">The SQL statement.</param>
    /// <param name="database">The live database (used to expand <c>SELECT *</c>).</param>
    /// <returns>The resolved names and FROM table.</returns>
    public static Resolved Parse(string sql, IDatabase database)
    {
        ArgumentNullException.ThrowIfNull(sql);
        ArgumentNullException.ThrowIfNull(database);

        if (!TryGetSelectList(sql, out var selectList, out var fromPart))
        {
            return new Resolved([], null);
        }

        var table = ParseFirstTable(fromPart);
        var names = new List<string>();
        foreach (var item in SplitTopLevel(selectList, ','))
        {
            var text = item.Trim();
            if (text.Length == 0)
            {
                continue;
            }

            if (text == "*")
            {
                ExpandStar(database, table, names);
                continue;
            }

            if (text.EndsWith(".*", StringComparison.Ordinal))
            {
                ExpandStar(database, text[..^2].Trim().Trim('"', '`', '[', ']'), names);
                continue;
            }

            names.Add(ParseOutputName(text));
        }

        return new Resolved(names, table);
    }

    /// <summary>
    /// Infers the engine data type: first from a non-null value in the rows, then from the engine schema for the
    /// column, and finally <c>String</c>.
    /// </summary>
    /// <param name="database">The live database.</param>
    /// <param name="table">The FROM table, or <c>null</c>.</param>
    /// <param name="column">The column name.</param>
    /// <param name="rows">The materialised rows (may be empty).</param>
    /// <returns>The inferred engine data type.</returns>
    public static SharpCoreDB.DataType InferDataType(
        IDatabase database,
        string? table,
        string column,
        IReadOnlyList<Dictionary<string, object>> rows)
    {
        foreach (var row in rows)
        {
            if (row.TryGetValue(column, out var value) && value is not null and not DBNull)
            {
                return ClrToDataType(value);
            }
        }

        if (!string.IsNullOrWhiteSpace(table))
        {
            try
            {
                foreach (var info in database.GetColumns(table))
                {
                    if (info.Name.Equals(column, StringComparison.OrdinalIgnoreCase) &&
                        Enum.TryParse<SharpCoreDB.DataType>(info.DataType, ignoreCase: true, out var parsed))
                    {
                        return parsed;
                    }
                }
            }
            catch
            {
                // Schema lookup is best-effort; an unknown table/shape falls back to String.
            }
        }

        return SharpCoreDB.DataType.String;
    }

    /// <summary>
    /// The engine data type names, from the schema, of the output columns that are plain references to a column of the
    /// one FROM table (<c>*</c>, <c>col</c>, <c>t.col</c>, <c>col AS alias</c>), keyed by output name. An expression, an
    /// aggregate or a join has no schema type and is left out, so a caller types it from its values.
    /// </summary>
    /// <param name="sql">The SQL statement.</param>
    /// <param name="database">The live database.</param>
    /// <returns>The data type name (<see cref="SharpCoreDB.DataType"/>) by output column name.</returns>
    public static Dictionary<string, string> ResolveSchemaTypes(string sql, IDatabase database)
    {
        ArgumentNullException.ThrowIfNull(sql);
        ArgumentNullException.ThrowIfNull(database);

        var types = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!TryGetSelectList(sql, out var selectList, out var fromPart))
        {
            return types;
        }

        var table = ParseFirstTable(fromPart);
        if (string.IsNullOrWhiteSpace(table) || FindTopLevelKeyword(fromPart, "JOIN") >= 0 || SplitTopLevel(TableClause(fromPart), ',').Skip(1).Any())
        {
            return types;
        }

        Dictionary<string, string> schema;
        try
        {
            schema = database.GetColumns(table).ToDictionary(static c => c.Name, static c => c.DataType, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return types;
        }

        foreach (var item in SplitTopLevel(selectList, ','))
        {
            var text = item.Trim();
            if (text == "*" || text.EndsWith(".*", StringComparison.Ordinal))
            {
                foreach (var column in database.GetColumns(table).Where(static c => !c.IsHidden))
                {
                    types[column.Name] = column.DataType;
                }

                continue;
            }

            var source = text;
            var output = ParseOutputName(text);
            var asIndex = text.LastIndexOf(" AS ", StringComparison.OrdinalIgnoreCase);
            if (asIndex >= 0)
            {
                source = text[..asIndex].Trim();
            }

            if (!IsSimpleIdentifier(source))
            {
                continue;
            }

            var dot = source.LastIndexOf('.');
            var name = (dot >= 0 ? source[(dot + 1)..] : source).Trim('"', '`', '[', ']');
            if (schema.TryGetValue(name, out var dataType))
            {
                types[output] = dataType;
            }
        }

        return types;
    }

    /// <summary>The FROM clause up to its WHERE, GROUP BY, ORDER BY, LIMIT or similar tail.</summary>
    private static string TableClause(string fromPart)
    {
        var end = fromPart.Length;
        foreach (var keyword in new[] { "WHERE", "GROUP", "ORDER", "LIMIT", "HAVING", "OFFSET", "UNION", "FOR" })
        {
            var at = FindTopLevelKeyword(fromPart, keyword);
            if (at >= 0 && at < end)
            {
                end = at;
            }
        }

        return fromPart[..end];
    }

    /// <summary>Maps a CLR value to an engine data type.</summary>
    /// <param name="value">The CLR value.</param>
    /// <returns>The engine data type.</returns>
    public static SharpCoreDB.DataType ClrToDataType(object? value) => value switch
    {
        int or short or byte or sbyte or uint or ushort => SharpCoreDB.DataType.Integer,
        long or ulong => SharpCoreDB.DataType.Long,
        double or float => SharpCoreDB.DataType.Real,
        decimal => SharpCoreDB.DataType.Decimal,
        bool => SharpCoreDB.DataType.Boolean,
        DateTime or DateTimeOffset => SharpCoreDB.DataType.DateTime,
        Guid => SharpCoreDB.DataType.Guid,
        byte[] => SharpCoreDB.DataType.Blob,
        float[] => SharpCoreDB.DataType.Vector,
        _ => SharpCoreDB.DataType.String,
    };

    /// <summary>Extracts the text between <c>SELECT [DISTINCT]</c> and the first top-level <c>FROM</c>.</summary>
    internal static bool TryGetSelectList(string sql, out string selectList, out string fromPart)
    {
        selectList = string.Empty;
        fromPart = string.Empty;

        var trimmed = sql.TrimStart();
        if (trimmed.Length < 7 || !trimmed.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var afterSelect = trimmed[6..].TrimStart();
        if (afterSelect.StartsWith("DISTINCT", StringComparison.OrdinalIgnoreCase))
        {
            afterSelect = afterSelect[8..].TrimStart();
        }

        var fromIndex = FindTopLevelKeyword(afterSelect, "FROM");
        if (fromIndex < 0)
        {
            selectList = afterSelect;
            return selectList.Length > 0;
        }

        selectList = afterSelect[..fromIndex];
        fromPart = afterSelect[(fromIndex + 4)..];
        return true;
    }

    /// <summary>Splits text on a delimiter that is not inside parentheses, quotes or brackets.</summary>
    internal static IEnumerable<string> SplitTopLevel(string text, char delimiter)
    {
        var depth = 0;
        var start = 0;
        char quote = '\0';

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];

            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                continue;
            }

            switch (c)
            {
                case '\'' or '"' or '`':
                    quote = c;
                    break;
                case '[':
                    quote = ']';
                    break;
                case '(':
                    depth++;
                    break;
                case ')':
                    if (depth > 0) depth--;
                    break;
                case var _ when c == delimiter && depth == 0:
                    yield return text[start..i];
                    start = i + 1;
                    break;
            }
        }

        yield return text[start..];
    }

    /// <summary>Finds a keyword at the top level (outside parentheses/quotes) with word boundaries.</summary>
    internal static int FindTopLevelKeyword(string text, string keyword)
    {
        var depth = 0;
        char quote = '\0';

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];

            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                continue;
            }

            switch (c)
            {
                case '\'' or '"' or '`':
                    quote = c;
                    continue;
                case '[':
                    quote = ']';
                    continue;
                case '(':
                    depth++;
                    continue;
                case ')':
                    if (depth > 0) depth--;
                    continue;
            }

            if (depth == 0 &&
                i + keyword.Length <= text.Length &&
                text.AsSpan(i, keyword.Length).Equals(keyword, StringComparison.OrdinalIgnoreCase))
            {
                var beforeOk = i == 0 || (!char.IsLetterOrDigit(text[i - 1]) && text[i - 1] != '_');
                var after = i + keyword.Length;
                var afterOk = after >= text.Length || (!char.IsLetterOrDigit(text[after]) && text[after] != '_');
                if (beforeOk && afterOk)
                {
                    return i;
                }
            }
        }

        return -1;
    }

    /// <summary>Resolves the output name of a single projection item (alias, identifier, or raw expression).</summary>
    internal static string ParseOutputName(string item)
    {
        var text = item.Trim();

        var asIndex = text.LastIndexOf(" AS ", StringComparison.OrdinalIgnoreCase);
        if (asIndex >= 0)
        {
            return text[(asIndex + 4)..].Trim().Trim('"', '`', '[', ']');
        }

        if (IsSimpleIdentifier(text))
        {
            var dot = text.LastIndexOf('.');
            return (dot >= 0 ? text[(dot + 1)..] : text).Trim('"', '`', '[', ']');
        }

        return text;
    }

    private static void ExpandStar(IDatabase database, string? table, List<string> names)
    {
        if (string.IsNullOrWhiteSpace(table))
        {
            return;
        }

        try
        {
            foreach (var column in database.GetColumns(table))
            {
                if (!column.IsHidden)
                {
                    names.Add(column.Name);
                }
            }
        }
        catch
        {
            // Unknown table for a star projection: emit nothing rather than a fabricated name.
        }
    }

    /// <summary>
    /// The first FROM table, as it is registered: each part unquoted and joined with a dot, so <c>"inv"."items"</c> and
    /// <c>"Mixed Case"."Odd Table"</c> name <c>inv.items</c> and <c>Mixed Case.Odd Table</c>. The name used to be cut at
    /// the first space and only its outer quotes trimmed (<c>inv"."items</c>), which named no table, so a RETURNING *
    /// into a quoted schema-qualified table was described with no columns.
    /// </summary>
    private static string? ParseFirstTable(string fromPart)
    {
        var text = fromPart.TrimStart();
        if (text.Length == 0 || text[0] == '(')
        {
            return null;
        }

        var parts = new List<SharpCoreDB.DataStructures.QualifiedName.NamePart>(2);
        if (SharpCoreDB.DataStructures.QualifiedName.ReadParts(text, 0, parts) == 0)
        {
            return null;
        }

        var first = parts[0];
        if (parts.Count == 1 && !first.Quoted &&
            (first.Text.Equals("WHERE", StringComparison.OrdinalIgnoreCase) ||
             first.Text.Equals("ORDER", StringComparison.OrdinalIgnoreCase) ||
             first.Text.Equals("LIMIT", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        return SharpCoreDB.DataStructures.QualifiedName.Join(parts, parts.Count);
    }

    private static bool IsSimpleIdentifier(string text)
    {
        if (text.Length == 0)
        {
            return false;
        }

        foreach (var c in text)
        {
            if (!char.IsLetterOrDigit(c) && c != '_' && c != '.' && c != '"' && c != '`' && c != '[' && c != ']')
            {
                return false;
            }
        }

        return true;
    }

}

