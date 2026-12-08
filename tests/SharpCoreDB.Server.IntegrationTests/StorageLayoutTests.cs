// <copyright file="StorageLayoutTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Server.IntegrationTests;

using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SharpCoreDB.Server.Core;
using Xunit;

/// <summary>
/// Pins the authoritative storage layout exposed by <see cref="DatabaseInstance.Layout"/> (issue #612). The
/// server builds the directory engine, so a database whose configured path ends in <c>.scdb</c> — and whose
/// <c>StorageMode</c> even says <c>SingleFile</c> — is still a <see cref="StorageLayout.Directory"/>. Backup and
/// restore route by this fact, not the extension, so a directory named <c>*.scdb</c> is copied/replaced as a
/// directory (the bug this refactor closes).
/// </summary>
public sealed class StorageLayoutTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "scdb-layout-" + Guid.NewGuid().ToString("N"));

    public StorageLayoutTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task Instance_HostingScdbNamedDirectory_ReportsDirectoryLayout()
    {
        var dbPath = Path.Combine(_root, "tenant.scdb");
        var config = new DatabaseInstanceConfiguration
        {
            Name = "tenant",
            DatabasePath = dbPath,
            StorageMode = "SingleFile",
            ConnectionPoolSize = 1,
        };

        await using var instance = new DatabaseInstance(config, NullLogger<DatabaseInstance>.Instance);
        await instance.InitializeAsync();

        // Reality wins over the configured mode and the extension: the server engine built a directory.
        Assert.Equal(StorageLayout.Directory, instance.Layout);
        Assert.True(Directory.Exists(dbPath));
        Assert.False(File.Exists(dbPath));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
