// <copyright file="IMvccSnapshot.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Storage.Mvcc;

/// <summary>
/// A pinned read snapshot of an <see cref="IMvccStore"/>: the read side of an autocommit statement (requirement R2).
/// It sees the committed state at <see cref="SnapshotLsn"/>, never an uncommitted write and never a later commit, and
/// it never waits for a writer. Until it is disposed the store's oldest active snapshot does not pass this one, so
/// purge and checkpoint keep the versions it reads.
/// </summary>
public interface IMvccSnapshot : IDisposable
{
    /// <summary>Gets the commit LSN this snapshot pinned — the watermark its reads use.</summary>
    long SnapshotLsn { get; }

    /// <summary>Reads a row as this snapshot sees it.</summary>
    /// <param name="table">The table.</param>
    /// <param name="key">The row key.</param>
    /// <returns>The visible value, or <see langword="null"/> when the row does not exist for this snapshot.</returns>
    byte[]? Read(string table, string key);

    /// <summary>Every row of a table visible at this snapshot.</summary>
    /// <param name="table">The table to scan.</param>
    /// <returns>The visible rows — key and value bytes.</returns>
    IReadOnlyList<MvccRow> Scan(string table);
}
