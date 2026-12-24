// <copyright file="CreateIndexMethod.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

/// <summary>
/// The optional <c>USING &lt;method&gt;</c> clause of <c>CREATE INDEX</c>. PostgreSQL writes it between the table and the
/// column list (<c>ON t USING btree (c)</c>); the engine has always read it after the column list too. Both storage
/// layouts read it through here so they accept and refuse the same spellings. SQLite has no such clause, and a
/// statement without one is unchanged.
/// </summary>
internal static class CreateIndexMethod
{
    /// <summary>The methods the engine implements.</summary>
    internal const string Supported = "btree, hash";

    /// <summary>
    /// Reads <c>USING &lt;method&gt;</c> at <paramref name="index"/> when it is there.
    /// </summary>
    /// <param name="text">The statement text.</param>
    /// <param name="index">Where the clause may start; whitespace before it is skipped.</param>
    /// <param name="method">The method name as written, unquoted, or <see langword="null"/> when there is no clause.</param>
    /// <param name="next">The position after the clause, or <paramref name="index"/> when there is none.</param>
    /// <returns><see langword="true"/> when a clause was read.</returns>
    internal static bool TryRead(ReadOnlySpan<char> text, int index, out string? method, out int next)
    {
        method = null;
        next = index;
        if (!SqlIdentifierScanner.TrySkipKeyword(text, index, "USING", out int afterUsing))
        {
            return false;
        }

        var start = SqlIdentifierScanner.SkipWhitespace(text, afterUsing);
        if (!SqlIdentifierScanner.TryReadIdentifier(text, start, out int nameStart, out int nameEnd))
        {
            throw new InvalidOperationException("CREATE INDEX requires an index method after USING (supported: " + Supported + ")");
        }

        method = SqlIdentifierScanner.IdentifierText(text[nameStart..nameEnd]);
        next = nameEnd;
        return true;
    }

    /// <summary>Maps a method name to the persisted index kind, refusing one the engine does not implement.</summary>
    /// <param name="method">The method name, any case.</param>
    /// <returns>The persisted kind.</returns>
    /// <exception cref="InvalidOperationException">The method is not supported.</exception>
    internal static string ToKind(string method)
    {
        if (method.Equals("btree", StringComparison.OrdinalIgnoreCase))
        {
            return PersistedIndexDto.BTreeKind;
        }

        if (method.Equals("hash", StringComparison.OrdinalIgnoreCase))
        {
            return PersistedIndexDto.HashKind;
        }

        throw new InvalidOperationException($"Index method '{method}' is not supported (supported: {Supported})");
    }
}
