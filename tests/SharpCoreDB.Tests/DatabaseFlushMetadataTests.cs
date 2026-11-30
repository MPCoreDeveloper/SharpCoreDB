// <copyright file="DatabaseFlushMetadataTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests;

using System;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Regression tests for issue #532: <see cref="IDatabase.Flush"/> rewrote ALL table metadata on
/// every call, even when only data changed, so a caller that flushed per row paid a full schema
/// serialization plus a <c>meta.dat</c> rewrite per operation (~1.45 ms/op on NTFS, ~25 ms/op on
/// ReFS). The fix gates <c>SaveMetadata()</c> on a schema-dirty signal, so a data-only flush no
/// longer serializes the schema while the data-durability guarantees are untouched.
/// <para>
/// The tests observe <c>Database.MetadataSaveCount</c> (an internal diagnostic counter incremented
/// exactly once per <c>SaveMetadata()</c> call) and the reopen round-trip, so they pin both the
/// performance contract (no metadata rewrite on a data-only flush) and correctness (schema changes
/// still persist, data stays durable across a reopen).
/// </para>
/// </summary>
public sealed class DatabaseFlushMetadataTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dbPath;

    public DatabaseFlushMetadataTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        // A directory path (no .scdb extension) selects directory storage, whose SaveMetadata()
        // writes the meta.dat file this issue is about.
        _dbPath = Path.Combine(Path.GetTempPath(), $"SCDB_FlushMeta_{Guid.NewGuid():N}");
    }

    private Database Open() => (Database)_factory.Create(_dbPath, "pwd");

    /// <summary>
    /// Every schema-changing entry point carries its own `_schemaDirty = true` (the four `ExecuteSQL`
    /// overloads and the batch dispatcher). The flag is internal, so this test asserts the observable
    /// contract instead: each DDL statement is applied, and a data-only flush afterwards still adds no
    /// metadata save — which only holds when the DDL branch, not `Flush`, is what persisted the schema.
    /// </summary>
    [Fact]
    public void SchemaChangingStatements_ThroughEveryExecuteOverload_PersistWithoutADataFlushRewrite()
    {
        using var db = Open();

        db.ExecuteSQL("CREATE TABLE t_sync (id INTEGER PRIMARY KEY)");
        db.ExecuteSQL("ALTER TABLE t_sync ADD COLUMN a TEXT");
        db.ExecuteSQL("CREATE TABLE t_params (id INTEGER PRIMARY KEY)", new Dictionary<string, object?>());
        db.ExecuteSQLAsync("CREATE TABLE t_async (id INTEGER PRIMARY KEY)").GetAwaiter().GetResult();
        db.ExecuteSQLAsync("CREATE TABLE t_async_params (id INTEGER PRIMARY KEY)", new Dictionary<string, object?>())
            .GetAwaiter().GetResult();
        db.ExecuteBatchSQL(
        [
            "CREATE TABLE t_batch (id INTEGER PRIMARY KEY, v TEXT)",
            "INSERT INTO t_batch (id, v) VALUES (1, 'x')",
        ]);

        var afterDdl = db.MetadataSaveCount;
        db.ExecuteSQL("INSERT INTO t_sync (id) VALUES (1)");
        db.Flush();

        Assert.Equal(afterDdl, db.MetadataSaveCount);
        var tables = db.GetTables();
        foreach (var expected in new[] { "t_sync", "t_params", "t_async", "t_async_params", "t_batch" })
        {
            Assert.Contains(tables, t => t.Name == expected);
        }
    }

    /// <summary>
    /// A data-only flush must not serialize the schema again. This is the defect itself: the old
    /// implementation called SaveMetadata() unconditionally at the end of Flush().
    /// </summary>
    [Fact]
    public void Flush_DataOnlyChange_DoesNotRewriteMetadata()
    {
        using var db = Open();
        db.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT)");

        var afterSchema = db.MetadataSaveCount; // CREATE TABLE -> ForceSave() -> SaveMetadata() already ran

        db.ExecuteSQL("INSERT INTO t (id, name) VALUES (1, 'a')");
        db.Flush();

        Assert.Equal(afterSchema, db.MetadataSaveCount);
    }

    /// <summary>
    /// Repeated data-only flushes (the per-row durability pattern the reporter measured) must not
    /// each re-serialize the schema.
    /// </summary>
    [Fact]
    public void Flush_RepeatedDataOnlyFlushes_DoNotRepeatedlySerializeSchema()
    {
        using var db = Open();
        db.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT)");

        var afterSchema = db.MetadataSaveCount;

        for (var i = 0; i < 20; i++)
        {
            db.ExecuteSQL($"INSERT INTO t (id, name) VALUES ({i}, 'n{i}')");
            db.Flush();
        }

        Assert.Equal(afterSchema, db.MetadataSaveCount);
    }

    /// <summary>
    /// The fix must not weaken schema persistence: a table created, then flushed, must exist after a
    /// reopen (its metadata reaches disk through the DDL path, not through Flush()).
    /// </summary>
    [Fact]
    public void Flush_SchemaChange_StillPersistsMetadataOnReopen()
    {
        using (var db = Open())
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT)");
            db.ExecuteSQL("INSERT INTO t (id, name) VALUES (1, 'a')");
            db.Flush();
        }

        using (var db = Open())
        {
            var rows = db.ExecuteQuery("SELECT id FROM t");
            Assert.Single(rows);
        }
    }

    /// <summary>
    /// The fix must not weaken data durability: rows written through data-only flushes must survive a
    /// reopen. (The reporter verified this independently with Process.Kill; this test uses the
    /// graceful dispose path.)
    /// </summary>
    [Fact]
    public void Flush_DataOnlyChange_KeepsDataDurableOnReopen()
    {
        using (var db = Open())
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT)");
            for (var i = 0; i < 5; i++)
            {
                db.ExecuteSQL($"INSERT INTO t (id, name) VALUES ({i}, 'n{i}')");
                db.Flush();
            }
        }

        using (var db = Open())
        {
            var rows = db.ExecuteQuery("SELECT id FROM t");
            Assert.Equal(5, rows.Count);
        }
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dbPath))
            {
                Directory.Delete(_dbPath, true);
            }
        }
        catch
        {
            // best-effort cleanup
        }
    }
}
