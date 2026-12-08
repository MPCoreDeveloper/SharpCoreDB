// <copyright file="StorageLayout.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Server.Core;

/// <summary>
/// The on-disk layout a hosted database actually uses (issue #612). This is the authoritative,
/// engine-derived fact — not a guess from the path extension — so backup and restore route a database by how
/// it is really stored. Today the server hosts every database through the directory engine, so
/// <see cref="Directory"/> is the only value produced; it becomes configuration-driven when true single-file
/// hosting (<c>SingleFileDatabase</c>) lands on #612.
/// </summary>
public enum StorageLayout
{
    /// <summary>A directory of database files — the server engine's current reality.</summary>
    Directory,

    /// <summary>A single <c>.scdb</c> file — not yet hostable by the server; reserved for #612.</summary>
    SingleFile,
}
