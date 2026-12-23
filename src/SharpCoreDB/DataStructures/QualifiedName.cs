// <copyright file="QualifiedName.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.DataStructures;

/// <summary>
/// Splits a catalog name into its schema and local name (issue #874). A schema is a prefix of the name a table or view
/// is registered under: <c>CREATE TABLE sales.orders</c> registers <c>sales.orders</c>, which lives in schema
/// <c>sales</c> with local name <c>orders</c>. An unqualified name lives in <see cref="DefaultSchema"/>.
/// </summary>
internal static class QualifiedName
{
    /// <summary>The most parts a name has: <c>database.schema.table.column</c>. A longer dotted run is not one name.</summary>
    internal const int MaxParts = 4;

    /// <summary>The schema of an unqualified name, as <c>information_schema</c> reports it.</summary>
    internal const string DefaultSchema = "public";

    /// <summary>Splits a registered name at its first dot.</summary>
    /// <param name="name">The name the object is registered under.</param>
    /// <returns>The schema (<see cref="DefaultSchema"/> when unqualified) and the local name.</returns>
    internal static (string Schema, string LocalName) Split(string name)
    {
        int dot = name.IndexOf('.');
        return dot > 0 && dot < name.Length - 1
            ? (name[..dot], name[(dot + 1)..])
            : (DefaultSchema, name);
    }

    /// <summary>
    /// The name a table gets from <c>ALTER TABLE old RENAME TO target</c>: an unqualified target stays in the old
    /// name's schema (<c>sales.orders RENAME TO orders2</c> is <c>sales.orders2</c>), as PostgreSQL renames within the
    /// schema; a qualified target is taken as written.
    /// </summary>
    /// <param name="oldName">The name the table is registered under.</param>
    /// <param name="target">The name the statement gives.</param>
    /// <returns>The name to register the table under.</returns>
    internal static string RenameTarget(string oldName, string target) =>
        ExplicitSchema(target) is null && ExplicitSchema(oldName) is { } schema ? schema + "." + target : target;

    /// <summary>The schema part of a registered name, or <c>null</c> when it is unqualified.</summary>
    /// <param name="name">The name the object is registered under.</param>
    /// <returns>The explicit schema, or <c>null</c>.</returns>
    internal static string? ExplicitSchema(string name)
    {
        int dot = name.IndexOf('.');
        return dot > 0 && dot < name.Length - 1 ? name[..dot] : null;
    }

    /// <summary>
    /// The flat name a written table name stands for: each part, bare or quoted with <c>""</c>, <c>[]</c> or
    /// <c>``</c>, is unquoted and the parts are joined with a dot. <c>"sales"."orders"</c>, <c>[sales].[orders]</c>,
    /// <c>sales."orders"</c> and <c>sales.orders</c> all name <c>sales.orders</c>; one quoted part that holds a dot
    /// (<c>"sales.orders"</c>) names the same flat key.
    /// </summary>
    /// <param name="written">The name as a statement writes it.</param>
    /// <returns>The name the object is registered under, or <paramref name="written"/> when it is not a name.</returns>
    internal static string Normalize(string written)
    {
        ArgumentNullException.ThrowIfNull(written);
        var text = written.AsSpan().Trim();
        var parts = new List<NamePart>(2);
        return text.Length > 0 && ReadParts(text, 0, parts) == text.Length
            ? Join(parts, parts.Count)
            : written;
    }

    /// <summary>
    /// Writes a registered name back as SQL: the schema and the local name are quoted apart, each only when
    /// <paramref name="quotePart"/> decides it must be, so <c>sales.orders</c> stays <c>sales.orders</c> and
    /// <c>my schema.t</c> becomes <c>"my schema".t</c>.
    /// </summary>
    /// <param name="name">The name the object is registered under.</param>
    /// <param name="quotePart">Quotes one part when it needs quoting.</param>
    /// <returns>The name as SQL.</returns>
    internal static string Format(string name, Func<string, string> quotePart)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(quotePart);
        return ExplicitSchema(name) is { } schema
            ? quotePart(schema) + "." + quotePart(name[(schema.Length + 1)..])
            : quotePart(name);
    }

    /// <summary>One part of a dotted name: its unquoted text and where it is written.</summary>
    /// <param name="Text">The part with its quotes removed and doubled closing quotes collapsed.</param>
    /// <param name="Quoted">Whether the part was quoted.</param>
    /// <param name="Start">The index of its first character (its opening quote).</param>
    /// <param name="End">The index just past its last character (its closing quote).</param>
    internal readonly record struct NamePart(string Text, bool Quoted, int Start, int End);

    /// <summary>
    /// Reads the dotted name that starts at <paramref name="index"/>: parts separated by a dot with no space around it.
    /// </summary>
    /// <param name="text">The statement text.</param>
    /// <param name="index">The index of the first part's first character.</param>
    /// <param name="parts">Receives the parts.</param>
    /// <returns>The index just past the last part, or <paramref name="index"/> when no part could be read.</returns>
    internal static int ReadParts(ReadOnlySpan<char> text, int index, List<NamePart> parts)
    {
        int end = ReadPart(text, index, parts);
        if (end == index)
        {
            return index;
        }

        // A fixed bound, not the text's length: a name has at most MaxParts parts, whatever follows it.
        for (int part = 1; part < MaxParts; part++)
        {
            if (end + 1 >= text.Length || text[end] != '.')
            {
                break;
            }

            int next = ReadPart(text, end + 1, parts);
            if (next == end + 1)
            {
                break;
            }

            end = next;
        }

        return end;
    }

    /// <summary>Joins the unquoted text of the first <paramref name="count"/> parts with dots.</summary>
    /// <param name="parts">The parts.</param>
    /// <param name="count">How many parts to join.</param>
    /// <returns>The flat name.</returns>
    internal static string Join(List<NamePart> parts, int count)
    {
        var builder = new StringBuilder(parts[0].Text);
        for (int i = 1; i < count; i++)
        {
            builder.Append('.').Append(parts[i].Text);
        }

        return builder.ToString();
    }

    /// <summary>Whether <paramref name="c"/> can start a bare name.</summary>
    /// <param name="c">The character.</param>
    /// <returns><c>true</c> for a letter or an underscore.</returns>
    internal static bool IsBareStart(char c) => char.IsLetter(c) || c == '_';

    private static int ReadPart(ReadOnlySpan<char> text, int index, List<NamePart> parts)
    {
        char open = text[index];
        if (open is '"' or '[' or '`')
        {
            return ReadQuotedPart(text, index, open == '[' ? ']' : open, parts);
        }

        if (!IsBareStart(open))
        {
            return index;
        }

        int end = index + 1;
        while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] is '_' or '$'))
        {
            end++;
        }

        parts.Add(new NamePart(text[index..end].ToString(), false, index, end));
        return end;
    }

    private static int ReadQuotedPart(ReadOnlySpan<char> text, int index, char close, List<NamePart> parts)
    {
        var builder = new StringBuilder();
        int i = index + 1;
        while (i < text.Length)
        {
            if (text[i] != close)
            {
                builder.Append(text[i]);
                i++;
            }
            else if (i + 1 < text.Length && text[i + 1] == close)
            {
                // A doubled closing quote is one character of the name.
                builder.Append(close);
                i += 2;
            }
            else
            {
                parts.Add(new NamePart(builder.ToString(), true, index, i + 1));
                return i + 1;
            }
        }

        return index;   // unterminated
    }
}
