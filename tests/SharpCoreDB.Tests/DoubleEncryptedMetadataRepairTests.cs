// <copyright file="DoubleEncryptedMetadataRepairTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Recovery for the databases 2.3.12 and earlier left behind. A whole-file write buffered inside a storage
/// transaction was encrypted before it was buffered and again on commit, so <c>meta.dat</c> carries two layers;
/// it decrypted once to ciphertext and the open failed with "Failed to parse database metadata JSON". The read path
/// now recovers exactly one extra layer when (and only when) the result is valid UTF-8, and rewrites the file with
/// a single encryption so the repair happens once.
/// </summary>
public sealed class DoubleEncryptedMetadataRepairTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly DatabaseFactory _factory;
    private readonly ICryptoService _crypto;
    private readonly string _path;

    public DoubleEncryptedMetadataRepairTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _provider = services.BuildServiceProvider();
        _factory = _provider.GetRequiredService<DatabaseFactory>();
        _crypto = _provider.GetRequiredService<ICryptoService>();
        _path = Path.Combine(Path.GetTempPath(), $"SCDB_DoubleEncrypted_{Guid.NewGuid():N}");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_path)) Directory.Delete(_path, true); } catch { }
        _provider.Dispose();
    }

    [Fact]
    public void Read_DoubleEncryptedTextBlob_ReturnsPlaintextAndRepairsTheFile()
    {
        const string content = "{\"tables\":[]}";
        Directory.CreateDirectory(_path);
        var file = Path.Combine(_path, "meta.dat");
        var key = _crypto.DeriveKey("pw", Convert.ToBase64String(new byte[32]));

        // Two layers, exactly what the pre-fix commit produced.
        var once = _crypto.Encrypt(key, Encoding.UTF8.GetBytes(content));
        File.WriteAllBytes(file, _crypto.Encrypt(key, once));

        var reader = new SharpCoreDB.Services.Storage(_crypto, key, new DatabaseConfig(), null);
        Assert.Equal(content, reader.Read(file));

        // The repair is persisted: one decrypt now yields the plaintext, so the next open needs no repair.
        var stored = File.ReadAllBytes(file);
        Assert.Equal(content, Encoding.UTF8.GetString(_crypto.Decrypt(key, stored)));
    }

    [Fact]
    public void Read_SingleEncryptedTextBlob_IsUnchangedAndNotRewritten()
    {
        const string content = "{\"tables\":[]}";
        Directory.CreateDirectory(_path);
        var file = Path.Combine(_path, "meta.dat");
        var key = _crypto.DeriveKey("pw", Convert.ToBase64String(new byte[32]));

        var encoded = _crypto.Encrypt(key, Encoding.UTF8.GetBytes(content));
        File.WriteAllBytes(file, encoded);

        var reader = new SharpCoreDB.Services.Storage(_crypto, key, new DatabaseConfig(), null);
        Assert.Equal(content, reader.Read(file));
        Assert.Equal(encoded, File.ReadAllBytes(file));
    }

    [Fact]
    public void Read_BinaryBlobThatIsNotDoubleEncrypted_StillReturnsTheSingleDecryptResult()
    {
        Directory.CreateDirectory(_path);
        var file = Path.Combine(_path, "blob.dat");
        var key = _crypto.DeriveKey("pw", Convert.ToBase64String(new byte[32]));

        // Valid ciphertext whose plaintext is not UTF-8 text: the recovery pass must not invent a second layer.
        var payload = new byte[] { 0xFF, 0xFE, 0x00, 0x81, 0x7F };
        File.WriteAllBytes(file, _crypto.Encrypt(key, payload));

        var reader = new SharpCoreDB.Services.Storage(_crypto, key, new DatabaseConfig(), null);
        var text = reader.Read(file);

        Assert.NotNull(text);
        Assert.Equal(Encoding.UTF8.GetString(payload), text);
    }

    [Fact]
    public async Task Reopen_DatabaseWithDoubleEncryptedMetadata_RecoversSchemaAndRewritesTheFile()
    {
        await using (var db = _factory.Create(_path, "pw"))
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT)");
            db.ExecuteSQL("INSERT INTO t VALUES (1, 'recovered')");
            db.ForceSave();
        }

        var metaPath = Path.Combine(_path, "meta.dat");
        var key = _crypto.DeriveKey(
            "pw",
            Convert.ToBase64String(File.ReadAllBytes(Path.Combine(_path, ".salt"))));

        // Wrap the good file in the second layer the pre-fix commit added.
        File.WriteAllBytes(metaPath, _crypto.Encrypt(key, File.ReadAllBytes(metaPath)));

        await using (var reopened = _factory.Create(_path, "pw"))
        {
            var rows = reopened.ExecuteQuery("SELECT name FROM t", new Dictionary<string, object?>());
            Assert.Equal("recovered", Convert.ToString(Assert.Single(rows)["name"]));
        }

        // The metadata on disk is single-encrypted again, so a second open has nothing to repair.
        var stored = File.ReadAllBytes(metaPath);
        var plaintext = Encoding.UTF8.GetString(_crypto.Decrypt(key, stored));
        Assert.Contains("\"tables\"", plaintext, StringComparison.Ordinal);

        await using var afterRepair = _factory.Create(_path, "pw");
        Assert.Single(afterRepair.ExecuteQuery("SELECT name FROM t", new Dictionary<string, object?>()));
    }
}
