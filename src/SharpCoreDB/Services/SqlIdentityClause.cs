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
    /// <summary>The <c>ALWAYS</c> identity generation, as <c>information_schema.columns.identity_generation</c> spells it.</summary>
    internal const string Always = "ALWAYS";

    /// <summary>The <c>BY DEFAULT</c> identity generation, as <c>information_schema.columns.identity_generation</c> spells it.</summary>
    internal const string ByDefault = "BY DEFAULT";

    // The optional parenthesised sequence options (`(START WITH 100 INCREMENT BY 5)`, PostgreSQL/ANSI) are captured
    // so the declared seed and step are honoured; up to issue #874 they were ignored and the key started at 1.
    private static readonly Regex IdentityRegex = new(
        @"\bGENERATED\s+(?<generation>ALWAYS|BY\s+DEFAULT)\s+AS\s+IDENTITY\b(?:\s*\((?<options>[^()]*)\))?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex StartWithRegex = new(
        @"\bSTART\s+(?:WITH\s+)?(?<value>[+-]?\d+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex IncrementByRegex = new(
        @"\bINCREMENT\s+(?:BY\s+)?(?<value>[+-]?\d+)",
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
    /// Reads how an identity column generates its values (issue #874): <see cref="Always"/> or <see cref="ByDefault"/>
    /// as declared by the ANSI clause. The T-SQL <c>IDENTITY(seed, step)</c> spelling reports <see cref="ByDefault"/>,
    /// because the engine accepts an explicit value for it.
    /// </summary>
    /// <param name="definition">The column definition text.</param>
    /// <param name="allowTsqlIdentity">Whether the T-SQL <c>IDENTITY(seed, step)</c> spelling is active.</param>
    /// <returns>The generation, or <see langword="null"/> when the definition declares no identity clause.</returns>
    internal static string? ReadGeneration(string definition, bool allowTsqlIdentity)
    {
        if (string.IsNullOrWhiteSpace(definition))
        {
            return null;
        }

        var match = IdentityRegex.Match(definition);
        if (match.Success)
        {
            return match.Groups["generation"].Value.StartsWith("A", StringComparison.OrdinalIgnoreCase) ? Always : ByDefault;
        }

        return allowTsqlIdentity && TsqlIdentityRegex.IsMatch(definition) ? ByDefault : null;
    }

    /// <summary>
    /// Reads the identity seed and step: <c>IDENTITY(seed, step)</c>, the ANSI clause's
    /// <c>(START WITH n INCREMENT BY m)</c> options, or the implicit <c>(1, 1)</c>.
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

        var identity = IdentityRegex.Match(definition);
        if (!identity.Success)
        {
            return false;
        }

        var options = identity.Groups["options"];
        if (options.Success)
        {
            seed = ReadOption(StartWithRegex, options.Value, seed);
            step = ReadOption(IncrementByRegex, options.Value, step);
            if (step == 0)
            {
                throw new InvalidOperationException("IDENTITY increment must not be zero.");
            }
        }

        return true;
    }

    private static long ReadOption(Regex option, string options, long fallback)
    {
        var match = option.Match(options);
        return match.Success
            ? long.Parse(match.Groups["value"].Value, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture)
            : fallback;
    }
}
