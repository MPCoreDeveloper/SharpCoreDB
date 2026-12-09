// <copyright file="StorageModeNamesTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SharpCoreDB.Server.Core;
using SharpCoreDB.Server.Core.Tenancy;
using Xunit;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Pins the single source of truth for the server's storage-mode strings (issue #612; Sonar <c>S1192</c>). Before
/// <see cref="StorageModeNames"/> the literal <c>"Directory"</c> stood in eleven places, and a default that disagreed
/// with the engine's own name is exactly how a directory database ended up labelled <c>SingleFile</c>. The cases: the
/// constants are the engine enum's names, the defaults handed out by the hosted-instance configuration and the tenancy
/// records use them, and a defaulted instance hosts a database whose engine mode is the one that string names.
/// </summary>
public sealed class StorageModeNamesTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "scdb-mode-names-" + Guid.NewGuid().ToString("N"));

    public StorageModeNamesTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void Constants_AreTheEngineEnumNames()
    {
        // Guards the `nameof` bridge: a hand-spelled replacement that drifts from the enum fails here.
        Assert.Equal(nameof(SharpCoreDB.StorageMode.Directory), StorageModeNames.Directory);
        Assert.Equal(nameof(SharpCoreDB.StorageMode.SingleFile), StorageModeNames.SingleFile);
    }

    [Fact]
    public void Defaults_OfConfigurationAndTenantMapping_AreTheSameMode()
    {
        // The eleven copies had one shared failure mode: one default drifting from the others. They now share a value.
        var config = new DatabaseInstanceConfiguration
        {
            Name = "defaults",
            DatabasePath = Path.Combine(_root, "defaults"),
        };

        var mapping = new TenantDatabaseMapping(
            Guid.NewGuid(), "tenant", "defaults", Path.Combine(_root, "defaults"));

        var created = TenantDatabaseMapping.Create(
            "tenant", "defaults", Path.Combine(_root, "defaults"));

        Assert.Equal(StorageModeNames.Directory, config.StorageMode);
        Assert.Equal(StorageModeNames.Directory, mapping.StorageMode);
        Assert.Equal(StorageModeNames.Directory, created.StorageMode);
    }

    [Fact]
    public async Task DefaultConfiguration_NamesTheModeTheEngineActuallyBuilds()
    {
        // The configured string and the mode the engine reports are the same fact; #612's original defect was a
        // default that claimed `SingleFile` while the directory engine was built.
        var config = new DatabaseInstanceConfiguration
        {
            Name = "defaults",
            DatabasePath = Path.Combine(_root, "defaults"),
            ConnectionPoolSize = 1,
        };

        await using var instance = new DatabaseInstance(config, NullLogger<DatabaseInstance>.Instance);
        await instance.InitializeAsync();

        Assert.Equal(StorageModeNames.Directory, instance.Database.StorageMode.ToString());
        Assert.Equal(StorageLayout.Directory, instance.Layout);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
