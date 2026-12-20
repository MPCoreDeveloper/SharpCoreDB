// <copyright file="CryptoAgilityV3PolicyTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests.Security;

using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Services.Cryptography;
using SharpCoreDB.Storage;
using SharpCoreDB.Storage.Scdb;
using Xunit;

/// <summary>Issue #767, phase P2: policy fail-closed checks and tamper detection on the v3 single-file format.</summary>
public sealed class CryptoAgilityV3PolicyTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"scdb-v3p-{Guid.NewGuid():N}.scdb");
    private readonly ServiceProvider _provider;
    private readonly DatabaseFactory _factory;

    public CryptoAgilityV3PolicyTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _provider = services.BuildServiceProvider();
        _factory = _provider.GetRequiredService<DatabaseFactory>();
    }

    public void Dispose()
    {
        _provider.Dispose();
        try
        {
            if (File.Exists(_path))
            {
                File.Delete(_path);
            }
        }
        catch (IOException)
        {
            // cleanup best-effort
        }
    }

    private DatabaseOptions Options(CryptoPolicy policy, string? password = null, byte[]? key = null) => new()
    {
        StorageMode = StorageMode.SingleFile,
        EnableEncryption = true,
        EncryptionPassword = password,
        EncryptionKey = key,
        CreateImmediately = true,
        CryptoPolicy = policy,
    };

    private void Seed(string password, DatabaseOptions options)
    {
        var db = _factory.CreateWithOptions(_path, password, options);
        try
        {
            db.ExecuteSQL("CREATE TABLE Secrets (Id INT, Data TEXT)");
            db.ExecuteSQL("INSERT INTO Secrets VALUES (1, 'classified-payload')");
            db.ForceSave();
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void V3ChaChaFile_FailsClosedUnderRevokedPolicy_AndMigrationPolicyOpensIt()
    {
        if (!ChaCha20Poly1305V1Suite.Instance.IsSupported)
        {
            return;
        }

        var policy = CryptoPolicy.For(AeadSuiteId.ChaCha20Poly1305V1).WithFormatV3();
        Seed("ChaCha-Password-123!", Options(policy, "ChaCha-Password-123!"));

        var revoked = policy.WithRevoked(AeadSuiteId.ChaCha20Poly1305V1).WithWrite(AeadSuiteId.Aes256GcmV1);
        var ex = Assert.Throws<RevokedCryptoSuiteException>(
            () => _factory.CreateWithOptions(_path, "ChaCha-Password-123!", Options(revoked, "ChaCha-Password-123!")));
        Assert.Contains("UpgradeCryptoSuiteAsync", ex.Message);

        var admin = revoked.WithRevokedForMigration();
        var db = (IDatabase)_factory.CreateWithOptions(_path, "ChaCha-Password-123!", Options(admin, "ChaCha-Password-123!"));
        try
        {
            Assert.Equal(AeadSuiteId.ChaCha20Poly1305V1, db.GetCryptoInfo().ActiveAead);
            Assert.Single(db.ExecuteQuery("SELECT * FROM Secrets"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void V3RawKeyFile_RoundTrips_AndWrongKeyOrTamperedBootstrapFails()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var policy = CryptoPolicy.For(AeadSuiteId.Aes256GcmV1).WithFormatV3();
        Seed("unused", Options(policy, key: key));

        var reopened = (IDatabase)_factory.CreateWithOptions(_path, "unused", Options(policy, key: key));
        try
        {
            Assert.Single(reopened.ExecuteQuery("SELECT * FROM Secrets"));
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }

        var wrongKey = RandomNumberGenerator.GetBytes(32);
        Assert.ThrowsAny<CryptographicException>(
            () => _factory.CreateWithOptions(_path, "unused", Options(policy, key: wrongKey)));

        var bytes = File.ReadAllBytes(_path);
        bytes[ScdbFileHeader.CRYPTO_BOOTSTRAP_OFFSET + 10] ^= 0x01;
        File.WriteAllBytes(_path, bytes);
        Assert.Throws<InvalidDataException>(
            () => _factory.CreateWithOptions(_path, "unused", Options(policy, key: key)));
    }

    [Fact]
    public void V3PasswordFile_WrongPassword_IsRejected()
    {
        var policy = CryptoPolicy.For(AeadSuiteId.Aes256GcmV1).WithFormatV3();
        Seed("Right-Password-123!", Options(policy, "Right-Password-123!"));
        var ex = Assert.Throws<InvalidOperationException>(
            () => _factory.CreateWithOptions(_path, "Wrong-Password-123!", Options(policy, "Wrong-Password-123!")));
        Assert.Contains("password", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task V3PasswordFile_ChangePasswordRewrapsOnly_BumpsKeyId_AndKeepsDataBlocksIdentical()
    {
        var policy = CryptoPolicy.For(AeadSuiteId.Aes256GcmV1).WithFormatV3();
        Seed("Old-Password-123!", Options(policy, "Old-Password-123!"));

        var before = File.ReadAllBytes(_path);
        var walOffset = (int)BitConverter.ToUInt64(before, 0x40);
        var beforeData = before[walOffset..];

        var db = (IDatabase)_factory.CreateWithOptions(_path, "Old-Password-123!", Options(policy, "Old-Password-123!"));
        EncryptionRotationResult result;
        try
        {
            result = await db.ChangeEncryptionPasswordAsync("New-Password-456!");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        Assert.True(result.Success);
        Assert.Equal(2, result.KeyId);
        Assert.Equal(0, result.BlocksReEncrypted);
        var after = File.ReadAllBytes(_path);
        Assert.Equal(beforeData, after[walOffset..]);

        var reopened = (IDatabase)_factory.CreateWithOptions(_path, "New-Password-456!", Options(policy, "New-Password-456!"));
        try
        {
            Assert.Single(reopened.ExecuteQuery("SELECT * FROM Secrets"));
            Assert.Equal(3, reopened.GetCryptoInfo().FormatVersion);
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }

        Assert.Throws<InvalidOperationException>(
            () => _factory.CreateWithOptions(_path, "Old-Password-123!", Options(policy, "Old-Password-123!")));
    }
}
