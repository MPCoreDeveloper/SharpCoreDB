// <copyright file="StorageLayout.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Server.Core;

/// <summary>
/// The on-disk layout a hosted database actually uses (issue #612). This is the authoritative,
/// engine-derived fact — not a guess from the path extension — so backup and restore route a database by how
/// it is really stored. It is read from the live engine's
/// <see cref="SharpCoreDB.Interfaces.IDatabase.StorageMode"/>, so it reports what was built: a configured
/// <see cref="StorageModeNames.SingleFile"/> hosts a real single file (<see cref="SingleFile"/>), every other mode —
/// and the default, <see cref="StorageModeNames.Directory"/> — builds the directory engine.
/// </summary>
public enum StorageLayout
{
    /// <summary>A directory of database files — the directory engine's layout.</summary>
    Directory,

    /// <summary>A single <c>.scdb</c> file, hosted through <c>SingleFileDatabase</c>.</summary>
    SingleFile,
}

/// <summary>
/// Maps a live engine's <see cref="SharpCoreDB.Interfaces.IDatabase.StorageMode"/> to a
/// <see cref="StorageLayout"/> (issue #612). Kept as its own pure function so both arms are unit-tested.
/// </summary>
public static class StorageLayoutRules
{
    /// <summary>
    /// Returns the layout of <paramref name="database"/>: <see cref="StorageLayout.SingleFile"/> when the engine
    /// reports <see cref="SharpCoreDB.StorageMode.SingleFile"/>, otherwise <see cref="StorageLayout.Directory"/>
    /// (also the answer for a not-yet-initialized instance, <c>null</c>).
    /// </summary>
    public static StorageLayout For(SharpCoreDB.Interfaces.IDatabase? database) =>
        database?.StorageMode == SharpCoreDB.StorageMode.SingleFile
            ? StorageLayout.SingleFile
            : StorageLayout.Directory;
}
