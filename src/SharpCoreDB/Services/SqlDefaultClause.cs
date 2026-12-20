// <copyright file="SqlDefaultClause.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Services;

using SharpCoreDB.Interfaces;
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;

/// <summary>
/// Reads the <c>DEFAULT</c> clause of a <c>CREATE TABLE</c> column definition — one reader for both storage
/// layouts, so the same DDL yields the same default (issue #546: neither parser read it at all, so a declared
/// default was silently ignored and every insert stored the type's zero value).
/// <para>
/// A constant becomes the column's default value (<see cref="DataStructures.ColumnInfo.DefaultValue"/>); an
/// expression the engine evaluates per row (<c>CURRENT_TIMESTAMP</c>, <c>GETDATE</c>, <c>GETUTCDATE</c>,
/// <c>NEWID</c>, <c>NEWSEQUENTIALID</c>, with or without a trailing <c>()</c>) becomes its default expression.
/// Anything else — including a parenthesised constant such as <c>DEFAULT (2 * 3)</c> — is constant-folded through
/// <see cref="SqlScalarExpression"/> when that yields a value, and otherwise kept as text rather than guessed.
/// </para>
/// <para>
/// <c>DEFAULT NULL</c> is reported as "no default", which is what inserting NULL means anyway.
/// </para>
/// </summary>
internal static class SqlDefaultClause
{
    /// <summary>Words that end the default value inside a column definition.</summary>
    private static readonly FrozenSet<string> StopWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "NOT", "NULL", "PRIMARY", "KEY", "UNIQUE", "CHECK", "COLLATE",
        "REFERENCES", "AUTO", "AUTOINCREMENT", "GENERATED", "CONSTRAINT", "DEFAULT",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Expressions the engine evaluates per row (<see cref="TypeConverter.EvaluateDefaultExpression"/>).</summary>
    private static readonly FrozenSet<string> EvaluatedExpressions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "CURRENT_TIMESTAMP", "GETDATE", "GETUTCDATE", "NEWID", "NEWSEQUENTIALID",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Reads a column definition's <c>DEFAULT</c> clause.
    /// </summary>
    /// <param name="columnDefinition">The column definition text (name, type, constraints).</param>
    /// <param name="value">The constant default, when the clause is a constant.</param>
    /// <param name="expression">The expression name, when the clause is an evaluable expression.</param>
    /// <returns><c>true</c> when a default was found.</returns>
    internal static bool TryRead(string columnDefinition, out object? value, out string? expression)
    {
        value = null;
        expression = null;

        if (string.IsNullOrWhiteSpace(columnDefinition))
        {
            return false;
        }

        int keyword = FindDefaultKeyword(columnDefinition);
        if (keyword < 0)
        {
            return false;
        }

        var text = ReadValueText(columnDefinition, keyword + "DEFAULT".Length);
        if (text.Length == 0)
        {
            return false;
        }

        var normalized = StripCallParentheses(text);
        if (EvaluatedExpressions.Contains(normalized))
        {
            expression = normalized.ToUpperInvariant();
            return true;
        }

        value = ParseConstant(text);
        return true;
    }

    /// <summary>Finds the top-level <c>DEFAULT</c> keyword, skipping the column name and any quoted text.</summary>
    private static int FindDefaultKeyword(string definition)
    {
        bool firstTokenSeen = false;
        for (int i = 0; i < definition.Length; i++)
        {
            char c = definition[i];

            if (!firstTokenSeen && !char.IsWhiteSpace(c))
            {
                // Skip the column name as one token (a quoted name may contain spaces).
                if (c is '\'' or '"' or '`' or '[')
                {
                    i = SkipQuoted(definition, i);
                }
                else
                {
                    while (i + 1 < definition.Length && !char.IsWhiteSpace(definition[i + 1]))
                    {
                        i++;
                    }
                }

                firstTokenSeen = true;
                continue;
            }

            if (c is '\'' or '"' or '`' or '[')
            {
                i = SkipQuoted(definition, i);
                continue;
            }

            if (char.IsLetter(c) && (i == 0 || !IsWordChar(definition[i - 1])))
            {
                int start = i;
                while (i + 1 < definition.Length && IsWordChar(definition[i + 1]))
                {
                    i++;
                }

                if (definition.AsSpan(start, i - start + 1).Equals("DEFAULT", StringComparison.OrdinalIgnoreCase))
                {
                    return start;
                }
            }
        }

        return -1;
    }

    /// <summary>Reads the value text after <c>DEFAULT</c>: quote- and parenthesis-aware, ending at the next constraint.</summary>
    private static string ReadValueText(string definition, int start)
    {
        var text = definition.AsSpan(start).TrimStart();
        int end = text.Length;
        int depth = 0;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];

            if (c is '\'' or '"' or '`')
            {
                i = SkipQuoted(text, i);
                continue;
            }

            if (c == '(')
            {
                depth++;
                continue;
            }

            if (c == ')')
            {
                if (depth == 0)
                {
                    end = i;
                    break;
                }

                depth--;
                continue;
            }

            if (depth == 0 && char.IsWhiteSpace(c))
            {
                int wordStart = i;
                while (wordStart < text.Length && char.IsWhiteSpace(text[wordStart]))
                {
                    wordStart++;
                }

                int wordEnd = wordStart;
                while (wordEnd < text.Length && IsWordChar(text[wordEnd]))
                {
                    wordEnd++;
                }

                if (wordEnd > wordStart &&
                    StopWords.GetAlternateLookup<ReadOnlySpan<char>>().Contains(text[wordStart..wordEnd]))
                {
                    end = i;
                    break;
                }
            }
        }

        return text[..end].Trim().ToString();
    }

    /// <summary>Skips a quoted section (single, double, backtick or bracket) and returns its closing index.</summary>
    private static int SkipQuoted(string text, int start) => SkipQuoted(text.AsSpan(), start);

    private static int SkipQuoted(ReadOnlySpan<char> text, int start)
    {
        char open = text[start];
        char close = open switch
        {
            '[' => ']',
            _ => open,
        };

        for (int i = start + 1; i < text.Length; i++)
        {
            if (text[i] != close)
            {
                continue;
            }

            // A doubled quote is an escaped quote, not the end of the literal.
            if (i + 1 < text.Length && text[i + 1] == close)
            {
                i++;
                continue;
            }

            return i;
        }

        return text.Length - 1;
    }

    /// <summary>Removes a trailing empty argument list: <c>CURRENT_TIMESTAMP()</c> → <c>CURRENT_TIMESTAMP</c>.</summary>
    private static string StripCallParentheses(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.EndsWith("()", StringComparison.Ordinal))
        {
            trimmed = trimmed[..^2].TrimEnd();
        }

        return trimmed;
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    /// <summary>Parses a constant default: NULL, a number, TRUE/FALSE, a quoted string, or a folded expression.</summary>
    private static object? ParseConstant(string text)
    {
        if (text.Equals("NULL", StringComparison.OrdinalIgnoreCase))
        {
            // DEFAULT NULL behaves exactly like having no default.
            return null;
        }

        if (bool.TryParse(text, out var boolean))
        {
            return boolean;
        }

        if (text.Length >= 2 && text[0] == '\'' && text[^1] == '\'')
        {
            return text[1..^1].Replace("''", "'", StringComparison.Ordinal);
        }

        if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer))
        {
            // Not a ternary: `cond ? (int)integer : integer` unifies to long, so the int branch would box a long
            // and an INTEGER column's serializer would throw InvalidCastException.
            if (integer is >= int.MinValue and <= int.MaxValue)
            {
                return (int)integer;
            }

            return integer;
        }

        if (decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
        {
            return number;
        }

        // A parenthesised or computed constant: DEFAULT (2 * 3), DEFAULT upper('a').
        if (SqlScalarExpression.TryParse(text, out var node))
        {
            try
            {
                var folded = SqlScalarExpression.Evaluate(node, []);
                if (folded is not null && folded is not DBNull)
                {
                    return folded;
                }
            }
            catch (InvalidOperationException)
            {
                // Not a constant expression — keep it as written rather than guessing.
            }
        }

        return text;
    }

    /// <summary>
    /// Applies <c>ALTER TABLE … ALTER COLUMN c SET DEFAULT &lt;value&gt;</c> — or <c>DROP DEFAULT</c> when
    /// <paramref name="valueText"/> is <see langword="null"/> — to a table, for both storage layouts. One writer so the
    /// directory and single-file parsers cannot disagree about which column a default lands on or how it is parsed;
    /// the storage paths persist the mutated lists themselves (metadata document / column block).
    /// </summary>
    /// <param name="table">The live table whose column default changes.</param>
    /// <param name="tableName">The table name, for the error message.</param>
    /// <param name="columnName">The column named after <c>ALTER COLUMN</c>, in any case.</param>
    /// <param name="valueText">The text after <c>SET DEFAULT</c>, or <see langword="null"/> for <c>DROP DEFAULT</c>.</param>
    /// <exception cref="InvalidOperationException">The column does not exist, or the default text is not a value the engine understands.</exception>
    internal static void ApplyColumnDefault(
        ITable table,
        string tableName,
        string columnName,
        string? valueText)
    {
        ArgumentNullException.ThrowIfNull(table);

        int columnIndex = -1;
        for (int i = 0; i < table.Columns.Count; i++)
        {
            if (string.Equals(table.Columns[i], columnName, StringComparison.OrdinalIgnoreCase))
            {
                columnIndex = i;
                break;
            }
        }

        if (columnIndex < 0)
        {
            throw new InvalidOperationException(
                $"Column '{columnName}' does not exist in table '{tableName}'.");
        }

        object? value = null;
        string? expression = null;
        if (valueText is not null && !valueText.Equals("NULL", StringComparison.OrdinalIgnoreCase))
        {
            // Reuse the column-definition reader: the text after SET DEFAULT is the same grammar as the value after a
            // DEFAULT keyword in CREATE TABLE (quoted constants, numbers, parenthesised constants, known expressions).
            if (!TryRead($"c DEFAULT {valueText}", out value, out expression))
            {
                throw new InvalidOperationException(
                    $"Unsupported DEFAULT value for column '{columnName}' in table '{tableName}': {valueText}");
            }
        }

        while (table.DefaultValues.Count <= columnIndex)
        {
            table.DefaultValues.Add(null);
        }

        while (table.DefaultExpressions.Count <= columnIndex)
        {
            table.DefaultExpressions.Add(null);
        }

        table.DefaultValues[columnIndex] = value;
        table.DefaultExpressions[columnIndex] = expression;
    }
}
