// <copyright file="DirectoryMetadataReopenAfterDdlTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Directory-mode metadata round trip across the shapes a host uses: a plain dispose (what the server
/// has on shutdown), an explicit <c>ForceSave()</c> (which the reopen canary always calls), the server's
/// own construction, concurrent DDL, and - the regression this class exists for - a schema save that
/// happens while a storage transaction is open. Buffered whole-file writes used to be encoded twice, so
/// <c>meta.dat</c> was double-encrypted and every reopen died with "Failed to parse database metadata
/// JSON" (measured on the 2.3.12 container: decrypting the file twice returned the valid JSON).
/// </summary>
public sealed class DirectoryMetadataReopenAfterDdlTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _path;

    public DirectoryMetadataReopenAfterDdlTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _path = Path.Combine(Path.GetTempPath(), $"SCDB_DirMetaReopen_{Guid.NewGuid():N}");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_path)) Directory.Delete(_path, true); } catch { }
    }

    [Fact]
    public async Task Reopen_AfterCreateTableWithoutForceSave_KeepsTable()
    {
        await using (var db = _factory.Create(_path, "pw"))
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT)");
        }

        await using var reopened = _factory.Create(_path, "pw");
        var rows = reopened.ExecuteQuery("SELECT id, name FROM t", new Dictionary<string, object?>());
        Assert.Empty(rows);
    }

    [Fact]
    public async Task Reopen_AfterCreateTableWithForceSave_KeepsTable()
    {
        await using (var db = _factory.Create(_path, "pw"))
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT)");
            db.ForceSave();
        }

        await using var reopened = _factory.Create(_path, "pw");
        var rows = reopened.ExecuteQuery("SELECT id, name FROM t", new Dictionary<string, object?>());
        Assert.Empty(rows);
    }

    /// <summary>
    /// The exact construction the SharpCoreDB.Server uses (<c>DatabaseRegistry.DatabaseInstance</c>):
    /// <c>new Database(services, path, password, isReadOnly, new DatabaseConfig())</c> with no storage
    /// provider, plus the server's own startup DDL (grants + tenant catalog).
    /// </summary>
    [Fact]
    public async Task Reopen_ServerStyleConstruction_KeepsSchema()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        using var provider = services.BuildServiceProvider();

        await using (var db = new Database(provider, _path, "pw", false, new DatabaseConfig()))
        {
            db.ExecuteSQL("CREATE TABLE database_grants (grant_id TEXT PRIMARY KEY, tenant_id TEXT)");
            db.ExecuteSQL("CREATE TABLE tenants (tenant_id TEXT PRIMARY KEY, name TEXT)");
            db.ExecuteSQL("CREATE TABLE demo (id INTEGER PRIMARY KEY, name TEXT)");
        }

        await using var reopened = new Database(provider, _path, "pw", false, new DatabaseConfig());
        var rows = reopened.ExecuteQuery("SELECT id, name FROM demo", new Dictionary<string, object?>());
        Assert.Empty(rows);
    }

    /// <summary>
    /// The server executes DDL from many threads at once (gRPC, REST, background services) against one
    /// <see cref="Database"/> instance. If concurrent metadata saves interleave, the file must still be
    /// readable on reopen.
    /// </summary>
    [Fact]
    public async Task Reopen_AfterConcurrentCreateTables_KeepsSchema()
    {
        await using (var db = _factory.Create(_path, "pw"))
        {
            var tasks = Enumerable.Range(0, 8)
                .Select(i => Task.Run(() => db.ExecuteSQL($"CREATE TABLE t{i} (id INTEGER, name TEXT)")))
                .ToArray();
            await Task.WhenAll(tasks);
        }

        await using var reopened = _factory.Create(_path, "pw");
        for (var i = 0; i < 8; i++)
        {
            var rows = reopened.ExecuteQuery($"SELECT id, name FROM t{i}", new Dictionary<string, object?>());
            Assert.Empty(rows);
        }
    }

    /// <summary>
    /// The server's write path: a session opens a storage transaction on its first write, the DDL makes
    /// the schema dirty, <c>Flush</c> persists it through <c>Storage.Write</c> — inside the transaction —
    /// and the session's commit flushes the buffer. Regression: the commit encoded the already-encoded
    /// bytes a second time, so <c>meta.dat</c> was double-encrypted and every reopen refused to start.
    /// </summary>
    [Fact]
    public async Task Reopen_AfterSchemaSaveInsideStorageTransaction_KeepsSchema()
    {
        await using (var db = _factory.Create(_path, "pw"))
        {
            db.BeginStorageTransactionOnly();
            db.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT)");
            db.Flush();
            db.CommitStorageTransaction();
        }

        await using var reopened = _factory.Create(_path, "pw");
        var rows = reopened.ExecuteQuery("SELECT id, name FROM t", new Dictionary<string, object?>());
        Assert.Empty(rows);
    }

    /// <summary>
    /// Unit shape of the same defect: a whole-file write buffered inside a storage transaction must read
    /// back unchanged after the commit.
    /// </summary>
    [Fact]
    public void Storage_WriteInsideTransaction_ReadsBackAfterCommit()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        using var provider = services.BuildServiceProvider();
        var crypto = provider.GetRequiredService<ICryptoService>();
        var key = crypto.DeriveKey("pw", Convert.ToBase64String(new byte[32]));
        var config = new DatabaseConfig();

        Directory.CreateDirectory(_path);
        var file = Path.Combine(_path, "meta.dat");

        var writer = new SharpCoreDB.Services.Storage(crypto, key, config, null);
        writer.BeginTransaction();
        writer.Write(file, "{\"tables\":[]}");
        writer.CommitSync();

        var reader = new SharpCoreDB.Services.Storage(crypto, key, config, null);
        Assert.Equal("{\"tables\":[]}", reader.Read(file));
    }
}

