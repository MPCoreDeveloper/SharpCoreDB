// <copyright file="SqlReservedKeywords.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

/// <summary>
/// SQL keywords that SQLite rejects as an unquoted table name; quoted forms (<c>"order"</c>, <c>[order]</c>)
/// remain valid identifiers (#1175).
/// </summary>
internal static class SqlReservedKeywords
{
    private static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "FROM", "WHERE", "JOIN", "ON", "USING", "GROUP", "HAVING", "ORDER", "LIMIT",
        "UNION", "INTERSECT", "EXCEPT", "RETURNING",
        "AND", "OR", "NOT", "IS", "IN", "BETWEEN", "EXISTS",
        "CASE", "WHEN", "THEN", "ELSE", "DISTINCT", "ALL", "AS",
        "VALUES", "INSERT", "INTO", "UPDATE", "DELETE", "SET", "CREATE", "TABLE", "DROP", "ALTER",
        "INDEX", "PRIMARY", "FOREIGN", "CONSTRAINT", "REFERENCES", "UNIQUE", "CHECK", "DEFAULT",
    };

    /// <summary>
    /// Returns whether <paramref name="keyword"/> is a keyword SQLite refuses as an unquoted table name.
    /// </summary>
    /// <param name="keyword">The candidate identifier.</param>
    /// <returns><see langword="true"/> for a reserved keyword.</returns>
    internal static bool IsReserved(string keyword) => Keywords.Contains(keyword);
}
