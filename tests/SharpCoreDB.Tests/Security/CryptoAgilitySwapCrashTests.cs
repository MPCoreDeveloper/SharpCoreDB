// <copyright file="CryptoAgilitySwapCrashTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests.Security;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Services.Cryptography;
using SharpCoreDB.Storage;
using Xunit;

/// <summary>Issue #767, phase P3: a failure before the swap leaves the original file intact (crash safety).</summary>
public sealed class CryptoAgilitySwapCrashTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"scdb-crash-{Guid.NewGuid():N}.scdb");
    private readonly ServiceProvider _provider;
    private readonly DatabaseFactory _factory;

    public CryptoAgilitySwapCrashTests()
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
    public async Task SingleFile_CrashBeforeSwap_LeavesOriginalReadableUnderA()
    {
        if (!ChaCha20Poly1305V1Suite.Instance.IsSupported)
        {
            return;
        }

        const string password = "Crash-Password-123!";
        var policyA = CryptoPolicy.For(AeadSuiteId.Aes256GcmV1).WithFormatV3();
        var seed = (IDatabase)_factory.CreateWithOptions(_path, password, Options(policyA, password));
        try
        {
            seed.ExecuteSQL("CREATE TABLE Items (Id INT)");
            seed.ExecuteSQL("INSERT INTO Items VALUES (7)");
            seed.ForceSave();
        }
        finally
        {
            (seed as IDisposable)?.Dispose();
        }

        var db = (IDatabase)_factory.CreateWithOptions(_path, password, Options(policyA, password));
        try
        {
            var checkpoints = new List<string>();
            var result = await db.UpgradeCryptoSuiteAsync(
                AeadSuiteId.ChaCha20Poly1305V1,
                new CryptoMigrationOptions
                {
                    Backup = true,
                    Verify = true,
                    OnCheckpoint = checkpoint =>
                    {
                        checkpoints.Add(checkpoint);
                        if (checkpoint == "after-copy")
                        {
                            throw new IOException("simulated crash before swap");
                        }
                    },
                });
            Assert.False(result.Success);
            Assert.Contains("before-copy", checkpoints);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        Assert.False(File.Exists(_path + ".migrate.tmp.scdb"));
        var reopened = (IDatabase)_factory.CreateWithOptions(_path, password, Options(policyA, password));
        try
        {
            Assert.Equal(AeadSuiteId.Aes256GcmV1, reopened.GetCryptoInfo().ActiveAead);
            Assert.Single(reopened.ExecuteQuery("SELECT * FROM Items"));
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }
}
