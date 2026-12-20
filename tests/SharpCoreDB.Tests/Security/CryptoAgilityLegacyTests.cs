// <copyright file="CryptoAgilityLegacyTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests.Security;

using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Services;
using SharpCoreDB.Storage;
using SharpCoreDB.Storage.Scdb;
using Xunit;

/// <summary>
/// Issue #767, phase P1: P1 is a refactor without a wire change — the legacy single-file format (v2 header,
/// wrapped DEK, PBKDF2 id 1) is byte-identical and the hot span paths stay allocation-free through the suite
/// dispatch.
/// </summary>
public sealed class CryptoAgilityLegacyTests : IDisposable
{
    private readonly string _scdbPath =
        Path.Combine(Path.GetTempPath(), $"scdb-agility-{Guid.NewGuid():N}.scdb");

    public void Dispose()
    {
        try
        {
            if (File.Exists(_scdbPath))
            {
                File.Delete(_scdbPath);
            }
        }
        catch (IOException)
        {
            // cleanup best-effort
        }
    }

    [Fact]
    public void LegacySingleFile_KeepsFormatV2Header_AndRoundTrips()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        var factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        var options = new DatabaseOptions
        {
            StorageMode = StorageMode.SingleFile,
            EnableEncryption = true,
            EncryptionPassword = "Legacy-Password-123!",
            CreateImmediately = true,
        };

        var db = factory.CreateWithOptions(_scdbPath, "Legacy-Password-123!", options);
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
        using (var stream = File.OpenRead(_scdbPath))
        {
            Assert.Equal(header.Length, stream.Read(header, 0, header.Length));
        }

        Assert.Equal(ScdbFileHeader.CURRENT_VERSION, BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(0x08, 2)));
        Assert.Equal(ScdbFileHeader.ENCRYPTION_MODE_FULL, header[0x10]);
        Assert.Equal(ScdbFileHeader.KDF_ALGORITHM_PBKDF2_SHA256, header[0x128]);
        Assert.Equal(ScdbFileHeader.KEY_MATERIAL_WRAPPED_DEK, header[0x129]);

        var fileBytes = File.ReadAllBytes(_scdbPath);
        Assert.False(fileBytes.AsSpan().IndexOf("classified-payload"u8) >= 0);

        var reopened = factory.CreateWithOptions(_scdbPath, "Legacy-Password-123!", options);
        try
        {
            var rows = reopened.ExecuteQuery("SELECT * FROM Secrets");
            Assert.Single(rows);
            Assert.Equal("classified-payload", rows[0]["Data"]);
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void SpanPaths_AllocateNothing_PerOperation()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var data = new byte[256];
        RandomNumberGenerator.Fill(data);
        var frame = new byte[data.Length + AesGcmEncryption.OverheadSize];
        var plain = new byte[data.Length];
        using var aes = new AesGcmEncryption(key);
        aes.Encrypt(data.AsSpan(), frame.AsSpan());
        aes.Decrypt(frame.AsSpan(), plain.AsSpan());

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
        {
            aes.Encrypt(data.AsSpan(), frame.AsSpan());
            aes.Decrypt(frame.AsSpan(), plain.AsSpan());
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        using var service = new CryptoService();
        var serviceFrame = service.Encrypt(key, data);
        Assert.True(service.TryDecrypt(key, serviceFrame, plain));
        var serviceBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
        {
            Assert.True(service.TryDecrypt(key, serviceFrame, plain));
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - serviceBefore);
    }
}
