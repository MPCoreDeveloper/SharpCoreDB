// <copyright file="CryptoAgilityV3SingleFileTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests.Security;

using System.Buffers.Binary;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Services.Cryptography;
using SharpCoreDB.Storage;
using SharpCoreDB.Storage.Scdb;
using Xunit;

/// <summary>Issue #767, phase P2: agile v3 single-file format — bootstrap, probe and policy reporting.</summary>
public sealed class CryptoAgilityV3SingleFileTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"scdb-v3-{Guid.NewGuid():N}.scdb");
    private readonly ServiceProvider _provider;
    private readonly DatabaseFactory _factory;

    public CryptoAgilityV3SingleFileTests()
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

    [Fact]
    public void V3PasswordFile_WritesBootstrap_ProbeReportsSuite_AndReopenReadsData()
    {
        var policy = CryptoPolicy.For(AeadSuiteId.Aes256GcmV1).WithFormatV3();
        var options = new DatabaseOptions
        {
            StorageMode = StorageMode.SingleFile,
            EnableEncryption = true,
            EncryptionPassword = "V3-Password-123!",
            CreateImmediately = true,
            CryptoPolicy = policy,
        };
        var db = _factory.CreateWithOptions(_path, "V3-Password-123!", options);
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

        var header = new byte[ScdbFileHeader.HEADER_SIZE];
        using (var stream = File.OpenRead(_path))
        {
            Assert.Equal(header.Length, stream.Read(header, 0, header.Length));
        }

        Assert.Equal(ScdbFileHeader.FORMAT_VERSION_AGILE, BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(0x08, 2)));
        Assert.Equal(ScdbFileHeader.ENCRYPTION_MODE_AGILE, header[0x10]);
        var flags = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(0x00C0, 8));
        Assert.True((flags & ScdbFileHeader.FEATURE_CRYPTO_BOOTSTRAP) != 0);
        var length = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(ScdbFileHeader.CRYPTO_BOOTSTRAP_LENGTH_FIELD, 4));
        var bootstrapBytes = new byte[length];
        using (var stream = File.OpenRead(_path))
        {
            stream.Position = ScdbFileHeader.CRYPTO_BOOTSTRAP_OFFSET;
            stream.ReadExactly(bootstrapBytes);
        }

        var bootstrap = CryptoBootstrap.Parse(bootstrapBytes);
        Assert.Equal(AeadSuiteId.Aes256GcmV1, bootstrap.AeadSuite);
        Assert.Single(bootstrap.Wraps);

        var identity = DatabaseProbe.Identify(_path);
        Assert.True(identity.IsDatabase);
        Assert.Equal(DatabaseLayout.SingleFile, identity.Layout);
        Assert.Equal(ScdbFileHeader.FORMAT_VERSION_AGILE, identity.FormatVersion);
        Assert.Equal(AeadSuiteId.Aes256GcmV1, identity.AeadSuite);
        Assert.Equal(KdfSuiteId.Pbkdf2Sha256V1, identity.KdfSuite);
        Assert.Equal(1, identity.WrapCount);

        var fileBytes = File.ReadAllBytes(_path);
        Assert.False(fileBytes.AsSpan().IndexOf("classified-payload"u8) >= 0);

        var reopened = (IDatabase)_factory.CreateWithOptions(_path, "V3-Password-123!", options);
        try
        {
            var info = reopened.GetCryptoInfo();
            Assert.Equal(3, info.FormatVersion);
            Assert.Equal(AeadSuiteId.Aes256GcmV1, info.ActiveAead);
            Assert.False(info.IsLegacyEnvelope);
            Assert.Single(info.Wraps);
            var rows = reopened.ExecuteQuery("SELECT * FROM Secrets");
            Assert.Single(rows);
            Assert.Equal("classified-payload", rows[0]["Data"]);
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }
}
