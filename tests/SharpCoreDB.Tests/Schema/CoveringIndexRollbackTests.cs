// <copyright file="CoveringIndexRollbackTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Schema;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Issue #979 (outside review, appendix E.13): on directory storage a covering index's payload kept the rolled-back
/// value after <c>ROLLBACK</c>, so an index-only read answered with a value the table no longer held — the sibling of
/// the plain-index finding E.1, on the covering-index feature of #932. The payload must be restored the way the row
/// is, on both index kinds (B-tree and hash), and stay right after a reopen.
/// </summary>
public sealed class CoveringIndexRollbackTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_CoveringRollback_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    public CoveringIndexRollbackTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        foreach (var db in this._opened)
        {
            try
            {
                (db as IDisposable)?.Dispose();
            }
            catch (Exception)
            {
                // A database that is already closed is not a test failure.
            }
        }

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
    public void BTreeCoveringIndex_RangeReadAfterRollback_ReturnsTheRestoredValue()
    {
        var db = Open("btree_rollback");
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, n INTEGER)");
        db.ExecuteSQL("INSERT INTO t (id, a, n) VALUES (1, 'x', 10), (2, 'y', 20), (3, 'z', 30)");
        db.ExecuteSQL("CREATE INDEX ix ON t(a) USING BTREE INCLUDE (n)");

        db.ExecuteSQL("BEGIN");
        db.ExecuteSQL("UPDATE t SET n = 0 WHERE id = 1");

        // Inside the transaction the covered read sees the updated value — the payload is live.
        Assert.Equal(["0", "20"], Values(db.ExecuteQuery("SELECT n FROM t WHERE a BETWEEN 'x' AND 'y'"), "n"));

        db.ExecuteSQL("ROLLBACK");

        // After the rollback the covered range read answers from the restored payload, not the rolled-back one.
        Assert.Equal(["10", "20"], Values(db.ExecuteQuery("SELECT n FROM t WHERE a BETWEEN 'x' AND 'y'"), "n"));

        // The base row agrees, and so does a reopen (the file was never changed by the rolled-back update).
        Assert.Equal("10", Values(db.ExecuteQuery("SELECT n FROM t WHERE id = 1"), "n")[0]);
        Close(db);

        var reopened = Open("btree_rollback");
        Assert.Equal(["10", "20"], Values(reopened.ExecuteQuery("SELECT n FROM t WHERE a BETWEEN 'x' AND 'y'"), "n"));
        Close(reopened);
    }

    [Fact]
    public void HashCoveringIndex_PointLookupAfterRollback_ReturnsTheRestoredValue()
    {
        var db = Open("hash_rollback");
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, n INTEGER)");
        db.ExecuteSQL("INSERT INTO t (id, a, n) VALUES (1, 'x', 10), (2, 'y', 20), (3, 'z', 30)");
        db.ExecuteSQL("CREATE INDEX ix ON t(a) INCLUDE (n)");

        db.ExecuteSQL("BEGIN");
        db.ExecuteSQL("UPDATE t SET n = 0 WHERE id = 1");
        Assert.Equal(["0"], Values(db.ExecuteQuery("SELECT n FROM t WHERE a = 'x'"), "n"));

        db.ExecuteSQL("ROLLBACK");

        // Issue #979 I2: the covering index and the base table agree after ROLLBACK on both index kinds.
        Assert.Equal(["10"], Values(db.ExecuteQuery("SELECT n FROM t WHERE a = 'x'"), "n"));
        Assert.Equal(["10"], Values(db.ExecuteQuery("SELECT n FROM t WHERE id = 1"), "n"));
        Close(db);

        var reopened = Open("hash_rollback");
        Assert.Equal(["10"], Values(reopened.ExecuteQuery("SELECT n FROM t WHERE a = 'x'"), "n"));
        Close(reopened);
    }

    private static string[] Values(IEnumerable<Dictionary<string, object>> rows, string column) =>
        [.. rows.Select(row => Convert.ToString(row[column], System.Globalization.CultureInfo.InvariantCulture) ?? "NULL")];

    private IDatabase Open(string name)
    {
        var db = this._factory.Create(Path.Combine(this._root, name), "pw");
        this._opened.Add(db);
        return db;
    }

    private void Close(IDatabase db)
    {
        db.Flush();
        (db as IDisposable)?.Dispose();
        this._opened.Remove(db);
    }
}
