// <copyright file="StorageFormatSwitcherTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Storage;

using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Storage;
using SharpCoreDB.Storage.Scdb;
using Xunit;

/// <summary>
/// <see cref="StorageFormatSwitcher"/> converts a database between the layouts when it is given both master passwords, and
/// keeps refusing when it is not — it holds an already-open provider and cannot open a second database without them.
/// </summary>
public sealed class StorageFormatSwitcherTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_Switcher_{Guid.NewGuid():N}");

    public StorageFormatSwitcherTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of a temp directory.
        }
    }

    [Fact]
    public async Task SwitchToScdb_WithPasswords_ConvertsTheDatabaseAndSwapsTheProvider()
    {
        var sourcePath = Path.Combine(_root, "source");
        var targetPath = Path.Combine(_root, "target.scdb");
        SeedDatabase(() => _factory.Create(sourcePath, "source-pw"));

        using var provider = DirectoryStorageProvider.Open(sourcePath, DatabaseOptions.CreateDirectoryDefault());
        MigrationResult result;
        using (var switcher = new StorageFormatSwitcher(provider))
        {
            result = await switcher.SwitchToScdbAsync(targetPath, "source-pw", "target-pw");

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(StorageMode.SingleFile, switcher.CurrentMode);
        }

        // The converted file is a real database with its own password.
        var converted = _factory.Create(targetPath, "target-pw");
        try
        {
            Assert.Equal("first", Convert.ToString(Assert.Single(converted.ExecuteQuery("SELECT body FROM notes"))["body"]));
        }
        finally
        {
            (converted as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public async Task SwitchToDirectory_WithPasswords_ConvertsTheDatabaseAndSwapsTheProvider()
    {
        var sourcePath = Path.Combine(_root, "source.scdb");
        var targetPath = Path.Combine(_root, "export");
        SeedDatabase(() => _factory.Create(sourcePath, "source-pw"));

        // The source is encrypted now that Create() honours the password (GHSA-86xv-48fp-47r6), so the provider needs
        // that password to open it. Its header says "encrypted", which is what turns encryption on here.
        var sourceOptions = DatabaseOptions.CreateSingleFileDefault();
        sourceOptions.EncryptionPassword = "source-pw";
        using var provider = SingleFileStorageProvider.Open(sourcePath, sourceOptions);
        using var switcher = new StorageFormatSwitcher(provider);

        var result = await switcher.SwitchToDirectoryAsync(targetPath, "source-pw", "target-pw");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(StorageMode.Directory, switcher.CurrentMode);

        var converted = _factory.Create(targetPath, "target-pw");
        try
        {
            Assert.Equal("first", Convert.ToString(Assert.Single(converted.ExecuteQuery("SELECT body FROM notes"))["body"]));
        }
        finally
        {
            (converted as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public async Task SwitchToScdb_WithoutPasswords_IsRefusedAndKeepsTheProvider()
    {
        var sourcePath = Path.Combine(_root, "source");
        var targetPath = Path.Combine(_root, "target.scdb");
        SeedDatabase(() => _factory.Create(sourcePath, "source-pw"));

        using var provider = DirectoryStorageProvider.Open(sourcePath, DatabaseOptions.CreateDirectoryDefault());
        using var switcher = new StorageFormatSwitcher(provider);

        var result = await switcher.SwitchToScdbAsync(targetPath);

        Assert.False(result.Success);
        Assert.Contains("passwords", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(targetPath));
        Assert.Same(provider, switcher.CurrentProvider);
    }

    private static void SeedDatabase(Func<IDatabase> open)
    {
        var database = open();
        try
        {
            database.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT)");
            database.ExecuteSQL("INSERT INTO notes (id, body) VALUES (1, 'first')");
        }
        finally
        {
            (database as IDisposable)?.Dispose();
        }
    }
}
