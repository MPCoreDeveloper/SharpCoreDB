// <copyright file="CryptoAgilitySwapDirectoryTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests.Security;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Services.Cryptography;
using SharpCoreDB.Storage;
using Xunit;

/// <summary>Issue #767, phase P3: directory <c>.crypto</c> bootstrap, swap test and O(1) password rewrap.</summary>
public sealed class CryptoAgilitySwapDirectoryTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"scdb-dirswap-{Guid.NewGuid():N}");
    private readonly ServiceProvider _provider;
    private readonly DatabaseFactory _factory;

    public CryptoAgilitySwapDirectoryTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _provider = services.BuildServiceProvider();
        _factory = _provider.GetRequiredService<DatabaseFactory>();
    }

    public void Dispose()
    {
        _provider.Dispose();
        foreach (var directory in Directory.EnumerateDirectories(Path.GetTempPath(), Path.GetFileName(_path) + "*"))
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
                // cleanup best-effort
            }
        }
    }

    private static DatabaseOptions Options(CryptoPolicy policy) => new()
    {
        StorageMode = StorageMode.Directory,
        CryptoPolicy = policy,
    };

    [Fact]
    public async Task Directory_SwapAtoB_UsesCryptoBootstrap_AndBackupOpensUnderA()
    {
        if (!ChaCha20Poly1305V1Suite.Instance.IsSupported)
        {
            return;
        }

        const string password = "DirSwap-Password-123!";
        var policyA = CryptoPolicy.For(AeadSuiteId.Aes256GcmV1).WithFormatV3();
        var seed = (IDatabase)_factory.CreateWithOptions(_path, password, Options(policyA));
        try
        {
            seed.ExecuteSQL("CREATE TABLE Items (Id INT, Name TEXT)");
            seed.ExecuteSQL("INSERT INTO Items VALUES (1, 'alpha')");
            seed.Flush();
        }
        finally
        {
            (seed as IDisposable)?.Dispose();
        }

        Assert.True(File.Exists(Path.Combine(_path, ".crypto")));
        var policyAB = CryptoPolicy.ForRead(AeadSuiteId.Aes256GcmV1, AeadSuiteId.ChaCha20Poly1305V1)
            .WithWrite(AeadSuiteId.ChaCha20Poly1305V1)
            .WithFormatV3();
        var db = (IDatabase)_factory.CreateWithOptions(_path, password, Options(policyAB));
        string backupPath;
        try
        {
            Assert.Equal(AeadSuiteId.Aes256GcmV1, db.GetCryptoInfo().ActiveAead);
            Assert.Single(db.ExecuteQuery("SELECT * FROM Items"));
            var result = await db.UpgradeCryptoSuiteAsync(
                AeadSuiteId.ChaCha20Poly1305V1,
                new CryptoMigrationOptions { Backup = true, Verify = true });
            Assert.True(result.Success, result.Error);
            Assert.NotNull(result.BackupPath);
            backupPath = result.BackupPath!;
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        Assert.True(Directory.Exists(backupPath));
        var bOnly = (IDatabase)_factory.CreateWithOptions(
            _path, password, Options(CryptoPolicy.For(AeadSuiteId.ChaCha20Poly1305V1).WithFormatV3()));
        try
        {
            Assert.Equal(AeadSuiteId.ChaCha20Poly1305V1, bOnly.GetCryptoInfo().ActiveAead);
            Assert.Single(bOnly.ExecuteQuery("SELECT * FROM Items"));
        }
        finally
        {
            (bOnly as IDisposable)?.Dispose();
        }

        var backup = (IDatabase)_factory.CreateWithOptions(
            backupPath, password, Options(CryptoPolicy.For(AeadSuiteId.Aes256GcmV1).WithFormatV3()));
        try
        {
            Assert.Equal(AeadSuiteId.Aes256GcmV1, backup.GetCryptoInfo().ActiveAead);
            Assert.Single(backup.ExecuteQuery("SELECT * FROM Items"));
        }
        finally
        {
            (backup as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void Directory_ChangePassword_RewrapsCryptoBootstrap_AndKeepsData()
    {
        if (!ChaCha20Poly1305V1Suite.Instance.IsSupported)
        {
            return;
        }

        var policy = CryptoPolicy.For(AeadSuiteId.ChaCha20Poly1305V1).WithFormatV3();
        var seed = (IDatabase)_factory.CreateWithOptions(_path, "Old-Dir-Password-123!", Options(policy));
        try
        {
            seed.ExecuteSQL("CREATE TABLE Items (Id INT)");
            seed.ExecuteSQL("INSERT INTO Items VALUES (5)");
            seed.Flush();
        }
        finally
        {
            (seed as IDisposable)?.Dispose();
        }

        var rotation = _factory.ChangePassword(_path, "Old-Dir-Password-123!", "New-Dir-Password-456!", options: Options(policy));
        Assert.True(rotation.Success, rotation.ErrorMessage);
        Assert.Equal(0, rotation.BlocksReEncrypted);

        Assert.Throws<InvalidOperationException>(
            () => _factory.CreateWithOptions(_path, "Old-Dir-Password-123!", Options(policy)));
        var reopened = (IDatabase)_factory.CreateWithOptions(_path, "New-Dir-Password-456!", Options(policy));
        try
        {
            Assert.Equal(AeadSuiteId.ChaCha20Poly1305V1, reopened.GetCryptoInfo().ActiveAead);
            Assert.Single(reopened.ExecuteQuery("SELECT * FROM Items"));
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }
}
