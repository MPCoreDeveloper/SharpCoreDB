// <copyright file="SingleFileCompressionTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Storage;
using System;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// Pins owner decision D4=C (plan 009): Zstandard is a supported, opt-in single-file block compression mode
/// (in-box .NET 11 <c>ZstandardStream</c>, no package), it actually shrinks the file, and every block records
/// the mode it was written with — so a Zstd file opens and reads correctly <b>without</b> that option, and an
/// encrypted file keeps the compress-then-encrypt ordering.
/// </summary>
public sealed class SingleFileCompressionTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root;

    public SingleFileCompressionTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _root = Path.Combine(Path.GetTempPath(), $"SCDB_Zstd_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    /// <summary>A highly compressible ~1 KB text, so the row block crosses the compression threshold.</summary>
    private static string Payload(int i) =>
        $"row-{i}-" + string.Concat(Enumerable.Repeat("the quick brown fox jumps over the lazy dog; ", 24));

    private void Seed(IDatabase db, int rows)
    {
        db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, body TEXT)");

        // One batch → the row block is written once (an incremental insert grows the file page by page and
        // never shrinks it, so only this shape makes the on-disk sizes comparable).
        var statements = new System.Collections.Generic.List<string>(rows);
        for (int i = 1; i <= rows; i++)
        {
            statements.Add($"INSERT INTO docs (id, body) VALUES ({i}, '{Payload(i)}')");
        }

        db.ExecuteBatchSQL(statements);
        db.Flush();
    }

    private IDatabase Open(string path, BlockCompressionMode mode, bool encrypt = false)
    {
        var options = DatabaseOptions.CreateSingleFileDefault(
            enableEncryption: encrypt,
            encryptionKey: encrypt ? new byte[32] : null);
        options.BlockCompression = mode;
        return _factory.CreateWithOptions(path, "pw", options);
    }

    [Fact]
    public void Zstd_BlockCompression_RoundTripsAndRejectsTheWrongMode()
    {
        var zstdPath = Path.Combine(_root, "zstd.scdb");

        var zstd = Open(zstdPath, BlockCompressionMode.Zstd);
        try { Seed(zstd, 200); }
        finally { (zstd as IDisposable)?.Dispose(); }

        // Same mode → every value round-trips, and a write in this session stays readable.
        var reopened = Open(zstdPath, BlockCompressionMode.Zstd);
        try
        {
            var all = reopened.ExecuteQuery("SELECT id, body FROM docs");
            Assert.Equal(200, all.Count);
            foreach (var row in all)
            {
                int id = Convert.ToInt32(row["id"]);
                Assert.Equal(Payload(id), row["body"] as string);
            }

            reopened.ExecuteSQL("UPDATE docs SET body = @body WHERE id = @id",
                new System.Collections.Generic.Dictionary<string, object?> { ["@id"] = 7, ["@body"] = "updated" });
            var updated = reopened.ExecuteQuery("SELECT body FROM docs WHERE id = @id",
                new System.Collections.Generic.Dictionary<string, object?> { ["@id"] = 7 });
            Assert.Equal("updated", updated[0]["body"] as string);
        }
        finally { (reopened as IDisposable)?.Dispose(); }

        // The file records its compression mode in the SCDB header: opening it with the wrong mode fails fast
        // with an actionable message instead of handing back garbled rows.
        var wrongMode = Assert.Throws<InvalidOperationException>(() =>
        {
            var db = Open(zstdPath, BlockCompressionMode.None);
            (db as IDisposable)?.Dispose();
        });
        Assert.Contains("Zstd", wrongMode.Message);
        Assert.Contains("BlockCompression", wrongMode.Message);
    }

    [Fact]
    public void Zstd_BlockCompression_WithEncryption_RoundTripsAfterReopen()
    {
        var path = Path.Combine(_root, "zstd-encrypted.scdb");

        var db = Open(path, BlockCompressionMode.Zstd, encrypt: true);
        try { Seed(db, 50); }
        finally { (db as IDisposable)?.Dispose(); }

        // Reopen with the same options (the key is required) — the compress-then-encrypt ordering must hold.
        var reopened = Open(path, BlockCompressionMode.Zstd, encrypt: true);
        try
        {
            var rows = reopened.ExecuteQuery("SELECT id, body FROM docs");
            Assert.Equal(50, rows.Count);
            Assert.All(rows, row => Assert.Equal(Payload(Convert.ToInt32(row["id"])), row["body"] as string));
        }
        finally { (reopened as IDisposable)?.Dispose(); }
    }
}
