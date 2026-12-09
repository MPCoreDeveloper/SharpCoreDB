// <copyright file="TableNameRules.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB;

using System;
using System.IO;

/// <summary>
/// The one guard between SQL text and the filesystem. A directory-mode table is stored as a single file named after
/// it — <c>&lt;database directory&gt;/&lt;name&gt;.dat</c> (or <c>.pages</c>, and <c>.pages.freelist</c>) — so a name
/// carrying a path separator, a parent-directory hop or a rooted path let <c>CREATE TABLE</c> and
/// <c>ALTER TABLE … RENAME TO</c> create, move or delete a file <em>outside</em> the database directory. That is a real
/// path-traversal sink (SonarCloud <c>roslyn.sonaranalyzer.security.cs:S2083</c>, BLOCKER), not a false positive: the
/// name arrives from the SQL statement, not from the host's configuration.
/// <para>
/// A quoted name may still hold spaces and punctuation — SQLite allows <c>"my table"</c> and the adapter suites rely on
/// it — but it cannot hold what turns a name into a path: separators, the <c>.</c> / <c>..</c> segments, a rooted path,
/// a trailing dot or space, or a character no portable file name accepts. Validation runs where the name enters the
/// engine (the CREATE and ALTER parsers), so every later derivation — the create, the drop, the rename retry, the
/// migrator — inherits a name that is provably one path segment inside the database directory.
/// </para>
/// </summary>
public static class TableNameRules
{
    /// <summary>
    /// Characters no portable file name may contain: the Windows set plus the Linux separators, so a database created
    /// on one OS keeps the same names on the other.
    /// </summary>
    private static readonly char[] UnsafeFileNameChars = ['\0', '/', '\\', '<', '>', ':', '"', '|', '?', '*'];

    /// <summary>
    /// Validates that <paramref name="tableName"/> can be the single path segment a table's storage file is named
    /// after.
    /// </summary>
    /// <param name="tableName">The bare table name (quoting already stripped).</param>
    /// <returns>The same name, so the call can wrap the value it guards.</returns>
    /// <exception cref="ArgumentException"><paramref name="tableName"/> is empty or would escape the database directory.</exception>
    public static string Validate(string tableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        if (!IsSafe(tableName))
        {
            throw new ArgumentException(
                $"Table name '{tableName}' cannot be used as a storage file name. A table is stored in one file " +
                "inside the database directory, so its name cannot carry a path separator, a '.' or '..' segment, " +
                "a rooted path, a trailing dot or space, or a character a file name cannot hold.",
                nameof(tableName));
        }

        return tableName;
    }

    /// <summary>
    /// Returns whether <paramref name="tableName"/> is usable as the single path segment a table's storage file is
    /// named after. See <see cref="Validate"/> for what is rejected and why.
    /// </summary>
    /// <param name="tableName">The bare table name (quoting already stripped).</param>
    /// <returns><see langword="true"/> when the name stays inside the database directory.</returns>
    public static bool IsSafe(string tableName)
    {
        if (string.IsNullOrWhiteSpace(tableName) || tableName is "." or "..")
        {
            return false;
        }

        // A leading or trailing space and a trailing dot are legal in the catalog but not in a file name: Windows
        // strips them, so `<name>.dat` would open a different file than the one this name describes.
        if (tableName.Trim() != tableName || tableName[^1] == '.')
        {
            return false;
        }

        if (tableName.IndexOfAny(UnsafeFileNameChars) >= 0 || Path.IsPathRooted(tableName))
        {
            return false;
        }

        return string.Equals(Path.GetFileName(tableName), tableName, StringComparison.Ordinal);
    }
}
