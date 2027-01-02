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
    [Trait("Category", "Allocation")]
    public void SpanPaths_AllocateNothing_PerOperation()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var data = new byte[256];
        RandomNumberGenerator.Fill(data);
        var frame = new byte[data.Length + AesGcmEncryption.OverheadSize];
        var plain = new byte[data.Length];

        // The platform's raw AesGcm is the allocation baseline: the engine's span paths must add exactly
        // nothing on top of the provider. Measuring the baseline on the same thread keeps this gate
        // meaningful on every platform, even when the provider itself performs a lazy allocation the
        // engine cannot control (the previous absolute-zero assertion went flaky on CI ubuntu-latest,
        // where the identical code passed and then failed across two consecutive runs).
        var rawNonce = new byte[12];
        var rawCipher = new byte[data.Length];
        var rawTag = new byte[16];
        var rawPlain = new byte[data.Length];
        RandomNumberGenerator.Fill(rawNonce);
        using var rawAes = new AesGcm(key, rawTag.Length);

        long rawEncryptDecryptDelta = MeasureAllocations(() =>
        {
            rawAes.Encrypt(rawNonce, data, rawCipher, rawTag);
            rawAes.Decrypt(rawNonce, rawCipher, rawTag, rawPlain);
        });

        using var aes = new AesGcmEncryption(key);
        long engineEncryptDecryptDelta = MeasureAllocations(() =>
        {
            aes.Encrypt(data.AsSpan(), frame.AsSpan());
            aes.Decrypt(frame.AsSpan(), plain.AsSpan());
        });

        Assert.Equal(rawEncryptDecryptDelta, engineEncryptDecryptDelta);

        using var service = new CryptoService();
        var serviceFrame = service.Encrypt(key, data);
        Assert.True(service.TryDecrypt(key, serviceFrame, plain));

        long rawDecryptDelta = MeasureAllocations(() =>
            rawAes.Decrypt(
                serviceFrame.AsSpan(0, 12),
                serviceFrame.AsSpan(12, data.Length),
                serviceFrame.AsSpan(12 + data.Length, 16),
                rawPlain));

        long serviceDecryptDelta = MeasureAllocations(() =>
            Assert.True(service.TryDecrypt(key, serviceFrame, plain)));

        Assert.Equal(rawDecryptDelta, serviceDecryptDelta);
    }

    /// <summary>
    /// Warms <paramref name="operation"/> past lazy initialization, then returns the smallest bytes
    /// allocated by one hundred measured iterations on the current thread across up to five windows.
    /// A real per-operation allocation shows up in every window; taking the smallest filters a one-off
    /// runtime or GC accounting spike on a shared CI worker (ubuntu-latest reported 5,960 bytes for one
    /// window while the same code measured zero in isolated and full-suite container runs).
    /// </summary>
    private static long MeasureAllocations(Action operation)
    {
        for (var i = 0; i < 100; i++)
        {
            operation();
        }

        long smallest = long.MaxValue;
        for (var window = 0; window < 5; window++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 100; i++)
            {
                operation();
            }

            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (allocated < smallest)
            {
                smallest = allocated;
            }

            if (smallest == 0)
            {
                break;
            }
        }

        return smallest;
    }
}
