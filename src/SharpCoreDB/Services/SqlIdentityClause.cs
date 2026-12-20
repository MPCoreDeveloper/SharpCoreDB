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

    /// <summary>Whether a column definition declares <c>GENERATED {ALWAYS|BY DEFAULT} AS IDENTITY</c>.</summary>
    /// <param name="definition">The column definition text.</param>
    /// <returns><see langword="true"/> when the identity clause is present.</returns>
    internal static bool IsIdentity(string definition) =>
        !string.IsNullOrWhiteSpace(definition) && IdentityRegex.IsMatch(definition);
}
