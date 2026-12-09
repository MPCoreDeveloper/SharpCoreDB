// <copyright file="StorageModeNames.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Server.Core;

/// <summary>
/// The string spellings of the engine's database-level <see cref="SharpCoreDB.StorageMode"/> as the server stores
/// them — <c>appsettings.json</c>, the tenant catalog and the provisioning defaults (issue #612).
/// <para>
/// The values are declared with <c>nameof</c> against the engine enum instead of being spelled by hand, so the server
/// cannot drift from the engine: renaming an enum member becomes a compile-time break here rather than a silently
/// misconfigured database. One source of truth also guarantees that the default handed out by
/// <see cref="DatabaseInstanceConfiguration"/> and <see cref="Tenancy.TenantDatabaseMapping"/> is the same value
/// <see cref="DatabaseInstance.BuildDatabase"/> compares against when it decides the on-disk layout.
/// </para>
/// </summary>
public static class StorageModeNames
{
    /// <summary>
    /// The directory layout (engine <see cref="SharpCoreDB.StorageMode.Directory"/>) — the server's default, and the
    /// layout the directory engine actually produces.
    /// </summary>
    public const string Directory = nameof(SharpCoreDB.StorageMode.Directory);

    /// <summary>
    /// A single <c>.scdb</c> file (engine <see cref="SharpCoreDB.StorageMode.SingleFile"/>).
    /// </summary>
    public const string SingleFile = nameof(SharpCoreDB.StorageMode.SingleFile);
}
