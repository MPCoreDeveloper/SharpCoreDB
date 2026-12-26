// <copyright file="IndexRollbackTests.cs" company="MPCoreDeveloper">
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
/// Issue #972 (outside review, appendix E.1): on directory storage <c>ROLLBACK</c> restored the row but left the plain
/// index entries as the transaction wrote them, so an indexed read answered with the rolled-back value — no error.
/// The hash index, the B-tree and a DELETE's index maintenance must all agree with the table again after the rollback,
/// and stay right across a reopen. The covering-index sibling is E.13 (#979).
/// </summary>
public sealed class IndexRollbackTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_IndexRollback_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    public IndexRollbackTests()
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

    [Theory]
    [InlineData("hash")]
    [InlineData("btree")]
    public void IndexedReadAfterRollback_ReturnsTheRestoredRows(string indexKind)
    {
        var name = $"index_rollback_{indexKind}";
        var db = Open(name);
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, n INTEGER)");
        db.ExecuteSQL("INSERT INTO t (id, a, n) VALUES (1, 'x', 10), (2, 'y', 20), (3, 'z', 30)");
        db.ExecuteSQL(indexKind == "btree"
            ? "CREATE INDEX ix ON t(a) USING BTREE"
            : "CREATE INDEX ix ON t(a)");

        db.ExecuteSQL("BEGIN");
        db.ExecuteSQL("UPDATE t SET a = 'chg' WHERE id = 1");
        db.ExecuteSQL("ROLLBACK");

        // E.1: the indexed read answers the restored row again, and nothing answers the rolled-back value.
        Assert.Equal(["1"], Ids(db.ExecuteQuery("SELECT id FROM t WHERE a = 'x'")));
        Assert.Empty(db.ExecuteQuery("SELECT id FROM t WHERE a = 'chg'"));

        // I2: the indexed read and a scan (LIKE takes no index) agree.
        Assert.Equal(
            Ids(db.ExecuteQuery("SELECT id FROM t WHERE a = 'x'")),
            Ids(db.ExecuteQuery("SELECT id FROM t WHERE a LIKE 'x'")));
        Assert.Equal(["1", "2", "3"], Ids(db.ExecuteQuery("SELECT id FROM t")));
        Close(db);

        // I3: after a reopen the rolled-back state is still what reads see.
        var reopened = Open(name);
        Assert.Equal(["1"], Ids(reopened.ExecuteQuery("SELECT id FROM t WHERE a = 'x'")));
        Assert.Empty(reopened.ExecuteQuery("SELECT id FROM t WHERE a = 'chg'"));
        Close(reopened);
    }

    [Fact]
    public void DeletedRowIndexEntry_IsBackAfterRollback()
    {
        var db = Open("delete_rollback");
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, n INTEGER)");
        db.ExecuteSQL("INSERT INTO t (id, a, n) VALUES (1, 'x', 10), (2, 'y', 20), (3, 'z', 30)");
        db.ExecuteSQL("CREATE INDEX ix ON t(a)");

        db.ExecuteSQL("BEGIN");
        db.ExecuteSQL("DELETE FROM t WHERE id = 1");
        db.ExecuteSQL("ROLLBACK");

        Assert.Equal(["1"], Ids(db.ExecuteQuery("SELECT id FROM t WHERE a = 'x'")));
        Assert.Equal(["1", "2", "3"], Ids(db.ExecuteQuery("SELECT id FROM t")));
        Close(db);
    }

    private static string[] Ids(IEnumerable<Dictionary<string, object>> rows) =>
        [.. rows.Select(row => Convert.ToString(row["id"], System.Globalization.CultureInfo.InvariantCulture) ?? "NULL")
            .Order(StringComparer.Ordinal)];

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
