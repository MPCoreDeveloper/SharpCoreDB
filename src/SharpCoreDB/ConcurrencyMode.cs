// <copyright file="ConcurrencyMode.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB;

/// <summary>
/// How one database admits writer transactions (requirement R-CW, design in
/// <c>docs/storage/MVCC_ENGINE_DESIGN.md</c>). Selected per database in <see cref="DatabaseConfig.ConcurrencyMode"/>.
/// </summary>
public enum ConcurrencyMode
{
    /// <summary>
    /// One writer at a time — the existing engine (directory or single-file layout). The default; every database
    /// created before this mode existed is one.
    /// </summary>
    SingleWriter = 0,

    /// <summary>
    /// Overlapping writers: the database's tables live on the MVCC row store
    /// (<see cref="Storage.Mvcc.IMvccStore"/>) — a transaction reads at its snapshot, writes row versions, and a second
    /// writer of the same row gets <see cref="Storage.Mvcc.MvccWriteConflictException"/> naming that row instead of
    /// waiting; a reader pins a snapshot and never waits for a writer. Directory layout only.
    /// </summary>
    MultiWriter = 1,
}
