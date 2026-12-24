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
    /// The engine data type names, from the schema, of the output columns that reference a column of the FROM
    /// sources (<c>*</c>, <c>col</c>, <c>t.col</c>, <c>col AS alias</c>), keyed by output name — across joins and
    /// comma-joined tables too (issue #902). An unqualified column of two sources is ambiguous and is left out, so a
    /// caller types it from its values; the aggregates whose result type the engine knows (<c>COUNT</c> is a 64-bit
    /// count, <c>MIN</c>/<c>MAX</c> keep their column's type) are resolved as well, every other expression is left
    /// out.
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

        var sources = ResolveSources(fromPart, database);
        if (sources.Count == 0)
        {
            return types;
        }

        foreach (var item in SplitTopLevel(selectList, ','))
        {
            var text = item.Trim();
            if (text.Length > 0)
            {
                AddItemTypes(types, text, sources);
            }
        }

        return types;
    }

    /// <summary>Adds the schema types of one projection item: a star, a column reference or a known aggregate.</summary>
    /// <param name="types">The type map being built.</param>
    /// <param name="text">The projection item.</param>
    /// <param name="sources">The FROM sources.</param>
    private static void AddItemTypes(Dictionary<string, string> types, string text, IReadOnlyList<FromSource> sources)
    {
        if (text == "*")
        {
            foreach (var source in sources)
            {
                AddVisibleColumns(types, source);
            }

            return;
        }

        if (text.EndsWith(".*", StringComparison.Ordinal))
        {
            if (FindSource(sources, text[..^2].Trim().Trim('"', '`', '[', ']')) is { } starSource)
            {
                AddVisibleColumns(types, starSource);
            }

            return;
        }

        var expression = text;
        var output = ParseOutputName(text);
        var asIndex = text.LastIndexOf(" AS ", StringComparison.OrdinalIgnoreCase);
        if (asIndex >= 0)
        {
            expression = text[..asIndex].Trim();
        }

        if (IsSimpleIdentifier(expression))
        {
            if (ResolveColumn(expression, sources) is { } dataType)
            {
                types[output] = dataType;
            }

            return;
        }

        if (TryResolveAggregate(expression, sources) is { } aggregateType)
        {
            types[output] = aggregateType;
        }
    }

    /// <summary>Adds a source's non-hidden columns to the type map, by column name.</summary>
    /// <param name="types">The type map being built.</param>
    /// <param name="source">The FROM source.</param>
    private static void AddVisibleColumns(Dictionary<string, string> types, FromSource source)
    {
        foreach (var column in source.Visible)
        {
            types[column.Name] = column.DataType;
        }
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

    /// <summary>
    /// Resolves a column reference — <c>col</c> or <c>t.col</c> — against the FROM sources. An unqualified name found
    /// in exactly one source takes that source's type; found in several it is ambiguous and yields
    /// <see langword="null"/>, so the caller falls back to the row values.
    /// </summary>
    /// <param name="expression">The column reference.</param>
    /// <param name="sources">The FROM sources.</param>
    /// <returns>The data type name, or <see langword="null"/>.</returns>
    private static string? ResolveColumn(string expression, IReadOnlyList<FromSource> sources)
    {
        var dot = expression.LastIndexOf('.');
        if (dot >= 0)
        {
            var source = FindSource(sources, expression[..dot].Trim().Trim('"', '`', '[', ']'));
            var name = expression[(dot + 1)..].Trim('"', '`', '[', ']');
            return source is not null && source.Columns.TryGetValue(name, out var qualifiedType) ? qualifiedType : null;
        }

        var column = expression.Trim('"', '`', '[', ']');
        string? resolved = null;
        foreach (var source in sources)
        {
            if (!source.Columns.TryGetValue(column, out var type))
            {
                continue;
            }

            if (resolved is not null)
            {
                return null; // present in two sources: ambiguous
            }

            resolved = type;
        }

        return resolved;
    }

    /// <summary>
    /// The result type of the aggregates whose type the engine knows: <c>COUNT</c> is a 64-bit count, <c>MIN</c> and
    /// <c>MAX</c> keep their argument column's type. Every other expression yields <see langword="null"/> and is typed
    /// from its values.
    /// </summary>
    /// <param name="expression">The projection item.</param>
    /// <param name="sources">The FROM sources.</param>
    /// <returns>The data type name, or <see langword="null"/>.</returns>
    private static string? TryResolveAggregate(string expression, IReadOnlyList<FromSource> sources)
    {
        var open = expression.IndexOf('(');
        if (open <= 0 || !expression.EndsWith(')'))
        {
            return null;
        }

        var function = expression[..open].Trim();
        var argument = expression[(open + 1)..^1].Trim();
        if (function.Equals("COUNT", StringComparison.OrdinalIgnoreCase))
        {
            return nameof(SharpCoreDB.DataType.Long);
        }

        if (function.Equals("MIN", StringComparison.OrdinalIgnoreCase) ||
            function.Equals("MAX", StringComparison.OrdinalIgnoreCase))
        {
            return IsSimpleIdentifier(argument) ? ResolveColumn(argument, sources) : null;
        }

        return null;
    }

    /// <summary>One FROM source: the registered table name, its alias and its columns.</summary>
    /// <param name="Table">The registered table name.</param>
    /// <param name="Alias">The alias, or the table name when none was written.</param>
    /// <param name="Visible">The non-hidden columns, in ordinal order.</param>
    /// <param name="Columns">Every column's data type name, keyed by column name.</param>
    private sealed record FromSource(
        string Table,
        string Alias,
        IReadOnlyList<SharpCoreDB.DataStructures.ColumnInfo> Visible,
        Dictionary<string, string> Columns);

    /// <summary>The FROM source whose alias, full name or local name is <paramref name="qualifier"/>.</summary>
    /// <param name="sources">The FROM sources.</param>
    /// <param name="qualifier">The written qualifier.</param>
    /// <returns>The source, or <see langword="null"/>.</returns>
    private static FromSource? FindSource(IReadOnlyList<FromSource> sources, string qualifier) =>
        sources.FirstOrDefault(source =>
            source.Alias.Equals(qualifier, StringComparison.OrdinalIgnoreCase) ||
            source.Table.Equals(qualifier, StringComparison.OrdinalIgnoreCase) ||
            SharpCoreDB.DataStructures.QualifiedName.Split(source.Table).LocalName.Equals(qualifier, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Resolves every FROM source of the table clause — the first table and the tables of <c>JOIN</c>s (left, right,
    /// inner, full, cross) and comma-joined tables — to its schema columns. A derived table (a parenthesised subquery)
    /// or an unknown table yields no source.
    /// </summary>
    /// <param name="fromPart">The FROM clause.</param>
    /// <param name="database">The live database.</param>
    /// <returns>The sources, in written order.</returns>
    private static List<FromSource> ResolveSources(string fromPart, IDatabase database)
    {
        var sources = new List<FromSource>();
        foreach (var piece in SplitJoinSources(TableClause(fromPart)))
        {
            if (TryResolveSource(piece, database) is { } source)
            {
                sources.Add(source);
            }
        }

        return sources;
    }

    /// <summary>Resolves one table piece of the table clause to its source, or <see langword="null"/> when it is a
    /// derived table (a parenthesised subquery) or an unknown table.</summary>
    /// <param name="piece">The table piece, with its optional alias and ON/USING condition.</param>
    /// <param name="database">The live database.</param>
    /// <returns>The source, or <see langword="null"/>.</returns>
    private static FromSource? TryResolveSource(string piece, IDatabase database)
    {
        // The ON/USING condition follows the table (and its alias); cut it before reading the name.
        var text = CutJoinCondition(piece.Trim());
        if (text.Length == 0 || text[0] == '(')
        {
            return null;
        }

        var parts = new List<SharpCoreDB.DataStructures.QualifiedName.NamePart>(2);
        var end = SharpCoreDB.DataStructures.QualifiedName.ReadParts(text.AsSpan(), 0, parts);
        if (end == 0)
        {
            return null;
        }

        var table = SharpCoreDB.DataStructures.QualifiedName.Join(parts, parts.Count);
        var alias = ReadAlias(text[end..], table);
        try
        {
            var columns = database.GetColumns(table);
            return columns.Count == 0
                ? null
                : new FromSource(
                    table,
                    alias,
                    [.. columns.Where(static c => !c.IsHidden)],
                    columns.ToDictionary(static c => c.Name, static c => c.DataType, StringComparer.OrdinalIgnoreCase));
        }
        catch
        {
            // Unknown table for this source: leave it out; its columns fall back to the value typing.
            return null;
        }
    }

    /// <summary>Cuts the <c>ON</c>/<c>USING</c> condition that follows a table piece off it.</summary>
    /// <param name="text">The trimmed table piece.</param>
    /// <returns>The piece without its join condition.</returns>
    private static string CutJoinCondition(string text)
    {
        var cut = FindTopLevelKeyword(text, "ON");
        var usingAt = FindTopLevelKeyword(text, "USING");
        if (usingAt >= 0 && (cut < 0 || usingAt < cut))
        {
            cut = usingAt;
        }

        return cut < 0 ? text : text[..cut].Trim();
    }

    /// <summary>Reads the alias of a table piece — <c>t</c>, <c>t LEFT</c> or <c>AS t</c> — falling back to the table's
    /// name when none is written.</summary>
    /// <param name="remainder">The piece's text after the table name.</param>
    /// <param name="table">The table name.</param>
    /// <returns>The alias.</returns>
    private static string ReadAlias(string remainder, string table)
    {
        var rest = remainder.Trim();
        if (rest.StartsWith("AS ", StringComparison.OrdinalIgnoreCase))
        {
            rest = rest[3..].Trim();
        }

        // The JOIN keyword split leaves the modifier that precedes it on the previous piece ("u LEFT"), so the
        // trailing modifiers are dropped before the alias is read.
        rest = StripTrailingJoinModifier(rest).Trim();
        return rest.Length > 0 && IsSimpleIdentifier(rest) ? rest.Trim('"', '`', '[', ']') : table;
    }

    /// <summary>Splits a table clause at the top-level commas and JOIN keywords, so each returned piece is one table reference.</summary>
    /// <param name="clause">The table clause.</param>
    /// <returns>The table pieces, in written order.</returns>
    private static IEnumerable<string> SplitJoinSources(string clause)
    {
        var depth = 0;
        char quote = '\0';
        var start = 0;
        var i = 0;

        while (i < clause.Length)
        {
            var c = clause[i];
            if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                }

                i++;
                continue;
            }

            if (c is '\'' or '"' or '`')
            {
                quote = c;
                i++;
                continue;
            }

            if (c == '[')
            {
                quote = ']';
                i++;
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
                if (depth > 0)
                {
                    depth--;
                }

                i++;
                continue;
            }

            if (c == ',' && depth == 0)
            {
                yield return clause[start..i];
                i++;
                start = i;
                continue;
            }

            if (depth == 0 && IsJoinKeywordAt(clause, i))
            {
                yield return clause[start..i];
                i += 4;
                start = i;
                continue;
            }

            i++;
        }

        yield return clause[start..];
    }

    /// <summary>Whether the keyword <c>JOIN</c> starts at <paramref name="index"/> as a whole word.</summary>
    /// <param name="text">The text.</param>
    /// <param name="index">The index to test.</param>
    /// <returns><see langword="true"/> when a <c>JOIN</c> keyword starts there.</returns>
    private static bool IsJoinKeywordAt(string text, int index) =>
        index + 4 <= text.Length &&
        text.AsSpan(index, 4).Equals("JOIN", StringComparison.OrdinalIgnoreCase) &&
        (index == 0 || (!char.IsLetterOrDigit(text[index - 1]) && text[index - 1] != '_')) &&
        (index + 4 >= text.Length || (!char.IsLetterOrDigit(text[index + 4]) && text[index + 4] != '_'));

    /// <summary>Whether the token qualifies a <c>JOIN</c> (it trails the table piece before the keyword) — it is not an alias.</summary>
    /// <param name="text">The trailing token.</param>
    /// <returns><see langword="true"/> for a join modifier.</returns>
    private static bool IsJoinModifier(string text) =>
        text.Equals("LEFT", StringComparison.OrdinalIgnoreCase) ||
        text.Equals("RIGHT", StringComparison.OrdinalIgnoreCase) ||
        text.Equals("INNER", StringComparison.OrdinalIgnoreCase) ||
        text.Equals("OUTER", StringComparison.OrdinalIgnoreCase) ||
        text.Equals("FULL", StringComparison.OrdinalIgnoreCase) ||
        text.Equals("CROSS", StringComparison.OrdinalIgnoreCase) ||
        text.Equals("NATURAL", StringComparison.OrdinalIgnoreCase);

    /// <summary>Drops the trailing <c>JOIN</c> modifier tokens ("u LEFT" → "u") from a table piece's remainder.</summary>
    /// <param name="text">The remainder after the table name.</param>
    /// <returns>The remainder without trailing join modifiers.</returns>
    private static string StripTrailingJoinModifier(string text)
    {
        while (text.Length > 0)
        {
            var space = text.LastIndexOfAny([' ', '\t', '\r', '\n']);
            var lastToken = space < 0 ? text : text[(space + 1)..];
            if (!IsJoinModifier(lastToken))
            {
                return text;
            }

            text = space < 0 ? string.Empty : text[..space].TrimEnd();
        }

        return text;
    }
}

