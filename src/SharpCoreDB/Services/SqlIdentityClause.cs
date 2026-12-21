// <copyright file="SqlIdentityClause.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Text.RegularExpressions;

/// <summary>
/// Recognises the standard identity column clause <c>GENERATED {ALWAYS|BY DEFAULT} AS IDENTITY</c> in a column
/// definition — one reader for both storage layouts and for both DDL paths (<c>CREATE TABLE</c> and
/// <c>ALTER TABLE … ADD COLUMN</c>).
/// <para>
/// An identity column is the engine's generated key column (<c>IsAuto</c>): its value is produced per row when the
/// INSERT omits it or writes <c>NULL</c>, and the sequence high-water mark persists with the table on both layouts.
/// SQLite's <c>INTEGER PRIMARY KEY</c> / <c>AUTOINCREMENT</c> is the same mechanism under a different spelling.
/// </para>
/// </summary>
internal static class SqlIdentityClause
{
    private static readonly Regex IdentityRegex = new(
        @"\bGENERATED\s+(?:ALWAYS|BY\s+DEFAULT)\s+AS\s+IDENTITY\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex TsqlIdentityRegex = new(
        @"\bIDENTITY\s*\(\s*(?<seed>[+-]?\d+)\s*,\s*(?<step>[+-]?\d+)\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    /// <summary>Whether a column definition declares an ANSI or T-SQL identity clause.</summary>
    /// <param name="definition">The column definition text.</param>
    /// <param name="allowTsqlIdentity">Whether the T-SQL <c>IDENTITY(seed, step)</c> spelling is active.</param>
    /// <returns><see langword="true"/> when the identity clause is present.</returns>
    internal static bool IsIdentity(string definition, bool allowTsqlIdentity = true) =>
        !string.IsNullOrWhiteSpace(definition) &&
        (IdentityRegex.IsMatch(definition) || (allowTsqlIdentity && TsqlIdentityRegex.IsMatch(definition)));

    /// <summary>
    /// Reads the identity seed and step: <c>IDENTITY(seed, step)</c> or the ANSI clause's implicit <c>(1, 1)</c>.
    /// </summary>
    /// <param name="definition">The column definition text.</param>
    /// <param name="seed">The first value generated.</param>
    /// <param name="step">The increment between generated values.</param>
    /// <returns><see langword="true"/> when an identity clause was present.</returns>
    internal static bool TryRead(string definition, out long seed, out long step) =>
        TryRead(definition, allowTsqlIdentity: true, out seed, out step);

    /// <summary>Reads the identity seed/step, optionally accepting the T-SQL <c>IDENTITY(seed, step)</c> spelling.</summary>
    internal static bool TryRead(string definition, bool allowTsqlIdentity, out long seed, out long step)
    {
        seed = 1;
        step = 1;
        if (string.IsNullOrWhiteSpace(definition))
        {
            return false;
        }

        if (allowTsqlIdentity)
        {
            var match = TsqlIdentityRegex.Match(definition);
            if (match.Success)
            {
                seed = long.Parse(match.Groups["seed"].Value, System.Globalization.CultureInfo.InvariantCulture);
                step = long.Parse(match.Groups["step"].Value, System.Globalization.CultureInfo.InvariantCulture);
                if (step == 0)
                {
                    throw new InvalidOperationException("IDENTITY increment must not be zero.");
                }

                return true;
            }
        }

        return IdentityRegex.IsMatch(definition);
    }
}
