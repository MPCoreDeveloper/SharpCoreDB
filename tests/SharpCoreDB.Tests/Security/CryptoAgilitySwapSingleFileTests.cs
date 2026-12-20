// <copyright file="CryptoAgilitySwapSingleFileTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests.Security;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Services.Cryptography;
using SharpCoreDB.Storage;
using Xunit;

/// <summary>Issue #767, phase P3: the single-file swap test (create under A, migrate A→B, revoke A).</summary>
public sealed class CryptoAgilitySwapSingleFileTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"scdb-swap-{Guid.NewGuid():N}.scdb");
    private readonly ServiceProvider _provider;
    private readonly DatabaseFactory _factory;

    public CryptoAgilitySwapSingleFileTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _provider = services.BuildServiceProvider();
        _factory = _provider.GetRequiredService<DatabaseFactory>();
    }

    public void Dispose()
    {
        _provider.Dispose();
        foreach (var file in Directory.EnumerateFiles(Path.GetTempPath(), Path.GetFileName(_path) + "*"))
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
                // cleanup best-effort
            }
        }
    }

    private static DatabaseOptions Options(CryptoPolicy policy, string password) => new()
    {
        StorageMode = StorageMode.SingleFile,
        EnableEncryption = true,
        EncryptionPassword = password,
        CreateImmediately = true,
        CryptoPolicy = policy,
    };

    [Fact]
    public async Task SingleFile_SwapAtoB_KeepsBackup_Verifies_AndRevokedAFailsClosed()
    {
        if (!ChaCha20Poly1305V1Suite.Instance.IsSupported)
        {
            return;
        }

        const string password = "Swap-Password-123!";
        var policyA = CryptoPolicy.For(AeadSuiteId.Aes256GcmV1).WithFormatV3();
        var seed = (IDatabase)_factory.CreateWithOptions(_path, password, Options(policyA, password));
        try
        {
            seed.ExecuteSQL("CREATE TABLE Items (Id INT, Name TEXT)");
            seed.ExecuteSQL("INSERT INTO Items VALUES (1, 'alpha'), (2, 'beta')");
            seed.ForceSave();
        }
        finally
        {
            (seed as IDisposable)?.Dispose();
        }

        var policyAB = CryptoPolicy.ForRead(AeadSuiteId.Aes256GcmV1, AeadSuiteId.ChaCha20Poly1305V1)
            .WithWrite(AeadSuiteId.ChaCha20Poly1305V1)
            .WithFormatV3();
        var db = (IDatabase)_factory.CreateWithOptions(_path, password, Options(policyAB, password));
        string backupPath;
        try
        {
            Assert.Equal(AeadSuiteId.Aes256GcmV1, db.GetCryptoInfo().ActiveAead);
            Assert.Equal(2, db.ExecuteQuery("SELECT * FROM Items").Count);

            var result = await db.UpgradeCryptoSuiteAsync(
                AeadSuiteId.ChaCha20Poly1305V1,
                new CryptoMigrationOptions { Backup = true, Verify = true });
            Assert.True(result.Success, result.Error);
            Assert.Equal(AeadSuiteId.ChaCha20Poly1305V1, result.TargetSuite);
            Assert.NotNull(result.BackupPath);
            backupPath = result.BackupPath!;
            Assert.Equal(AeadSuiteId.ChaCha20Poly1305V1, db.GetCryptoInfo().ActiveAead);
            Assert.Equal(2, db.ExecuteQuery("SELECT * FROM Items").Count);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        Assert.True(File.Exists(backupPath));

        var bOnly = (IDatabase)_factory.CreateWithOptions(
            _path, password, Options(CryptoPolicy.For(AeadSuiteId.ChaCha20Poly1305V1).WithFormatV3(), password));
        try
        {
            Assert.Equal(AeadSuiteId.ChaCha20Poly1305V1, bOnly.GetCryptoInfo().ActiveAead);
            Assert.Equal(2, bOnly.ExecuteQuery("SELECT * FROM Items").Count);
        }
        finally
        {
            (bOnly as IDisposable)?.Dispose();
        }

        var backup = (IDatabase)_factory.CreateWithOptions(
            backupPath, password, Options(CryptoPolicy.For(AeadSuiteId.Aes256GcmV1).WithFormatV3(), password));
        try
        {
            Assert.Equal(AeadSuiteId.Aes256GcmV1, backup.GetCryptoInfo().ActiveAead);
            Assert.Equal(2, backup.ExecuteQuery("SELECT * FROM Items").Count);
        }
        finally
        {
            (backup as IDisposable)?.Dispose();
        }

        var revokedA = CryptoPolicy.For(AeadSuiteId.Aes256GcmV1).WithFormatV3()
            .WithRevoked(AeadSuiteId.Aes256GcmV1);
        var ex = Assert.Throws<RevokedCryptoSuiteException>(
            () => _factory.CreateWithOptions(backupPath, password, Options(revokedA, password)));
        Assert.Contains("UpgradeCryptoSuiteAsync", ex.Message);

        var admin = revokedA.WithRevokedForMigration();
        var adminDb = (IDatabase)_factory.CreateWithOptions(backupPath, password, Options(admin, password));
        try
        {
            Assert.Equal(2, adminDb.ExecuteQuery("SELECT * FROM Items").Count);
        }
        finally
        {
            (adminDb as IDisposable)?.Dispose();
        }
    }
}
