// <copyright file="BlockNames.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Storage.Scdb;

using System.Security.Cryptography;
using System.Text;

/// <summary>
/// Builds the block names of the single-file layout.
/// </summary>
/// <remarks>
/// <para>
/// A block name is stored in the fixed 32-byte <c>Name</c> field of <see cref="BlockEntry"/>, so it can never be
/// longer than <see cref="BlockEntry.MAX_NAME_LENGTH"/> characters. The historical convention —
/// <c>table:{tableName}:{suffix}</c> — spends 7 characters on the framing and up to 8 on the suffix, which leaves a
/// table name of at most 17 characters. A longer name produced a block the file accepted and the block registry
/// could not serialise, so the failure surfaced later, at the next flush, as
/// <c>ArgumentException: Block name too long: 37 &gt; 31</c>: the server's own
/// <c>CREATE TABLE tenant_lifecycle_events</c> (23 characters, plus <c>table:</c> and <c>:columns</c> = 37) made
/// every single-file database unstartable.
/// </para>
/// <para>
/// Names that fit are returned byte-for-byte as before, so every file written so far keeps resolving to the same
/// blocks. A name that does not fit is shortened to <c>table:{head}:{digest}:{suffix}</c>, where <c>head</c> is the
/// longest prefix that fits and <c>digest</c> is the first eight hex characters of the table name's SHA-256 — which
/// keeps two long names sharing a prefix apart. Only names that could never be written before are affected, so no
/// existing database needs migrating.
/// </para>
/// </remarks>
internal static class BlockNames
{
    /// <summary>Prefix of a table-owned block.</summary>
    internal const string TablePrefix = "table:";

    /// <summary>Prefix of a persisted vector-index artifact.</summary>
    internal const string VectorArtifactPrefix = "sys:vec:";

    /// <summary>Separator between a table name (or its digest) and the block suffix.</summary>
    internal const string Separator = ":";

    /// <summary>Length of the hash that replaces a table name too long to fit.</summary>
    internal const int DigestLength = 8;

    /// <summary>
    /// Builds <c>table:{tableName}:{suffix}</c>, shortened deterministically when that would exceed the limit.
    /// </summary>
    /// <param name="tableName">The table the block belongs to.</param>
    /// <param name="suffix">Block kind: <c>data</c>, <c>overflow</c>, <c>columns</c> or <c>indexes</c>.</param>
    /// <returns>A block name of at most <see cref="BlockEntry.MAX_NAME_LENGTH"/> characters.</returns>
    internal static string Table(string tableName, string suffix)
    {
        ArgumentException.ThrowIfNullOrEmpty(tableName);
        ArgumentException.ThrowIfNullOrEmpty(suffix);

        var full = $"{TablePrefix}{tableName}{Separator}{suffix}";
        if (full.Length <= BlockEntry.MAX_NAME_LENGTH)
        {
            return full;
        }

        // "table:" + head + ":" + digest + ":" + suffix
        var budget = BlockEntry.MAX_NAME_LENGTH
            - TablePrefix.Length
            - Separator.Length
            - DigestLength
            - Separator.Length
            - suffix.Length;

        var head = Truncate(tableName, Math.Max(budget, 1));
        return $"{TablePrefix}{head}{Separator}{Digest(tableName)}{Separator}{suffix}";
    }

    /// <summary>
    /// Builds <c>sys:vec:{tableName}.{columnName}</c>, shortened deterministically when that would exceed the limit.
    /// </summary>
    /// <param name="tableName">The table the vector index belongs to.</param>
    /// <param name="columnName">The indexed VECTOR column.</param>
    /// <returns>A block name of at most <see cref="BlockEntry.MAX_NAME_LENGTH"/> characters.</returns>
    internal static string VectorArtifact(string tableName, string columnName)
    {
        ArgumentException.ThrowIfNullOrEmpty(tableName);
        ArgumentException.ThrowIfNullOrEmpty(columnName);

        var full = $"{VectorArtifactPrefix}{tableName}.{columnName}";
        if (full.Length <= BlockEntry.MAX_NAME_LENGTH)
        {
            return full;
        }

        // "sys:vec:" + head + "." + digest
        var budget = BlockEntry.MAX_NAME_LENGTH - VectorArtifactPrefix.Length - 1 - DigestLength;
        var head = Truncate(tableName, Math.Max(budget, 1));
        return $"{VectorArtifactPrefix}{head}.{Digest(tableName)}";
    }

    /// <summary>
    /// Cuts <paramref name="value"/> to <paramref name="maxLength"/> characters without splitting a surrogate pair.
    /// </summary>
    /// <param name="value">Value to shorten.</param>
    /// <param name="maxLength">Maximum number of UTF-16 characters.</param>
    /// <returns>The shortened value.</returns>
    private static string Truncate(string value, int maxLength)
    {
        if (value.Length <= maxLength)
        {
            return value;
        }

        var cut = maxLength;
        if (char.IsHighSurrogate(value[cut - 1]))
        {
            cut--;
        }

        return value[..cut];
    }

    /// <summary>
    /// First <see cref="DigestLength"/> hex characters of the SHA-256 of <paramref name="value"/>.
    /// </summary>
    /// <param name="value">Value to digest.</param>
    /// <returns>Eight lowercase hex characters.</returns>
    private static string Digest(string value)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..DigestLength];
}
