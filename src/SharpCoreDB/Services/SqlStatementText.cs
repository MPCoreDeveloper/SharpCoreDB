// <copyright file="SqlStatementText.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

/// <summary>
/// The normalisation every SQL entry point applies to one statement before any reader sees it: comments are
/// whitespace (<see cref="SqlComments"/>), a trailing statement terminator is not part of the statement
/// (issue #1096), and qualified names are spelled the way the readers understand
/// (<see cref="SqlQualifiedNames"/>).
/// </summary>
/// <remarks>
/// The trailing <c>;</c> used to survive into the last clause of the statement: the tokeniser kept it attached to
/// the WHERE predicate (<c>id = 1;</c>, <c>n &lt; @p;</c>), so the evaluators compared against the text <c>"1;"</c>
/// and returned the wrong rows — without an error — in SELECT and UPDATE on both layouts. Removing the terminator
/// once, where the statement enters the engine, keeps every clause reader free of its own strip.
/// </remarks>
internal static class SqlStatementText
{
    /// <summary>
    /// Returns <paramref name="sql"/> with comments removed, the trailing statement terminator trimmed and
    /// qualified names normalised; the same instance when nothing changes.
    /// </summary>
    /// <param name="sql">The statement text as the caller wrote it.</param>
    /// <returns>The normalised statement text.</returns>
    internal static string Normalize(string sql) =>
        SqlQualifiedNames.Normalize(TrimTerminator(SqlComments.Strip(sql)));

    /// <summary>
    /// Removes trailing whitespace and semicolons from <paramref name="sql"/>. A semicolon inside a quoted literal
    /// stays: the literal's closing quote is the last character of the text, so only a terminator after the last
    /// token can end the string with <c>;</c>.
    /// </summary>
    /// <param name="sql">The statement text (comments already removed).</param>
    /// <returns>The statement without its trailing terminator, or <paramref name="sql"/> when there is none.</returns>
    internal static string TrimTerminator(string sql)
    {
        if (string.IsNullOrEmpty(sql))
        {
            return sql;
        }

        int end = sql.Length;
        while (end > 0 && char.IsWhiteSpace(sql[end - 1]))
        {
            end--;
        }

        if (end == 0 || sql[end - 1] != ';')
        {
            return sql;
        }

        while (end > 0 && (sql[end - 1] == ';' || char.IsWhiteSpace(sql[end - 1])))
        {
            end--;
        }

        return end == 0 ? string.Empty : sql[..end];
    }
}
