// <copyright file="BatchTransactionFlushTests.cs" company="MPCoreDeveloper">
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
/// Pins a batch transaction that buffers more than one file write. `TransactionBuffer.Flush()` enumerated the
/// pending-write list while `Storage.WriteBytes()` re-entered the same buffer — every write inside a
/// transaction is buffered — so the enumeration threw <c>Collection was modified</c> as soon as a commit had
/// two or more pending writes. A batch that creates a table and inserts rows does exactly that: the schema
/// file plus the table data.
/// </summary>
public sealed class BatchTransactionFlushTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_BatchFlush_{Guid.NewGuid():N}");

    public BatchTransactionFlushTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of a temp directory.
        }
    }

    [Fact]
    public void ExecuteBatchSql_WithDdlAndRows_CommitsAndSurvivesReopen()
    {
        var path = Path.Combine(_root, $"db_{Guid.NewGuid():N}");
        var db = _factory.Create(path, "pw");
        try
        {
            db.ExecuteBatchSQL(
            [
                "CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)",
                "INSERT INTO t (id, v) VALUES (1, 'x')",
                "INSERT INTO t (id, v) VALUES (2, 'y')",
            ]);

            Assert.Equal(2, db.ExecuteQuery("SELECT id FROM t").Count);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        var reopened = _factory.Create(path, "pw");
        try
        {
            Assert.Equal(2, reopened.ExecuteQuery("SELECT id FROM t").Count);
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void ExecuteBatchSql_WithTwoRowsOnly_Commits()
    {
        var path = Path.Combine(_root, $"db_{Guid.NewGuid():N}");
        var db = _factory.Create(path, "pw");
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");

            db.ExecuteBatchSQL(
            [
                "INSERT INTO t (id, v) VALUES (1, 'a')",
                "INSERT INTO t (id, v) VALUES (2, 'b')",
            ]);

            Assert.Equal(2, db.ExecuteQuery("SELECT id FROM t").Count);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }
}
