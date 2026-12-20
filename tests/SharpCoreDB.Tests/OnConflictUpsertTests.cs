// <copyright file="OnConflictUpsertTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// SQLite's <c>INSERT … ON CONFLICT [(columns)] DO NOTHING | DO UPDATE SET … [WHERE …]</c>: the upsert the AST parser
/// read but no execution path honoured — the insert raised its key violation. The clause is applied per row on both
/// storages: DO NOTHING skips the conflicting row, DO UPDATE updates the stored row (<c>excluded.col</c>, a literal or
/// a bare column in SET; WHERE can skip the update), a target limits which conflict reacts, and a multi-row statement
/// handles each row in turn. Every expected result is SQLite 3.49's.
/// </summary>
public sealed class OnConflictUpsertTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public OnConflictUpsertTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_Upsert_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_Upsert_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static readonly string[] Fixture =
    [
        "CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT, n INTEGER)",
        "INSERT INTO t VALUES (1, 'a', 10)",
        "INSERT INTO t VALUES (2, 'b', 20)",
        "CREATE TABLE u (id INTEGER PRIMARY KEY, code TEXT UNIQUE, n INTEGER)",
        "INSERT INTO u VALUES (1, 'x', 10)",
    ];

    private static string Dump(IDatabase db, string sql)
        => string.Join(";", db.ExecuteQuery(sql).Select(row => string.Join("|", row.Values.Select(Val))));

    private static string DumpRows(IEnumerable<Dictionary<string, object>> rows)
        => string.Join(";", rows.Select(row => string.Join("|", row.Values.Select(Val))));

    private static string Val(object? value) => value switch
    {
        null or DBNull => "NULL",
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    private void OnBoth(Action<IDatabase> action)
    {
        IDatabase? dir = null;
        IDatabase? scdb = null;
        try
        {
            dir = _factory.Create(_dirPath, "pw");
            scdb = _factory.Create(_scdbPath, "pw");
            foreach (var stmt in Fixture)
            {
                dir.ExecuteSQL(stmt);
                scdb.ExecuteSQL(stmt);
            }

            action(dir);
            action(scdb);
        }
        finally
        {
            (dir as IDisposable)?.Dispose();
            (scdb as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void DoNothing_SkipsConflictingRow_AndInsertsNonConflicting()
    {
        OnBoth(db =>
        {
            db.ExecuteSQL("INSERT INTO t VALUES (1, 'dup', 99) ON CONFLICT(id) DO NOTHING");
            Assert.Equal("1|a|10;2|b|20", Dump(db, "SELECT id, name, n FROM t ORDER BY id"));

            db.ExecuteSQL("INSERT INTO t VALUES (3, 'c', 30) ON CONFLICT(id) DO NOTHING");
            Assert.Equal("1|a|10;2|b|20;3|c|30", Dump(db, "SELECT id, name, n FROM t ORDER BY id"));

            // A bare ON CONFLICT (no target) reacts to every conflict.
            db.ExecuteSQL("INSERT INTO t VALUES (3, 'dup', 99) ON CONFLICT DO NOTHING");
            Assert.Equal("1|a|10;2|b|20;3|c|30", Dump(db, "SELECT id, name, n FROM t ORDER BY id"));
        });
    }

    [Fact]
    public void DoUpdate_WithExcluded_UpdatesTheExistingRow()
    {
        OnBoth(db =>
        {
            db.ExecuteSQL("INSERT INTO t VALUES (1, 'upd', 99) ON CONFLICT(id) DO UPDATE SET name = excluded.name, n = excluded.n");
            Assert.Equal("1|upd|99;2|b|20", Dump(db, "SELECT id, name, n FROM t ORDER BY id"));
        });
    }

    [Fact]
    public void DoUpdate_WithLiteral_KeepsOtherColumns()
    {
        OnBoth(db =>
        {
            db.ExecuteSQL("INSERT INTO t VALUES (1, 'ignored', 5) ON CONFLICT(id) DO UPDATE SET n = 77");
            Assert.Equal("1|a|77;2|b|20", Dump(db, "SELECT id, name, n FROM t ORDER BY id"));
        });
    }

    [Fact]
    public void DoUpdate_And_DoNothing_HonourAUniqueColumnTarget()
    {
        OnBoth(db =>
        {
            db.ExecuteSQL("INSERT INTO u VALUES (9, 'x', 99) ON CONFLICT(code) DO UPDATE SET n = excluded.n");
            Assert.Equal("1|x|99", Dump(db, "SELECT id, code, n FROM u ORDER BY id"));

            db.ExecuteSQL("INSERT INTO u VALUES (9, 'x', 55) ON CONFLICT(code) DO NOTHING");
            Assert.Equal("1|x|99", Dump(db, "SELECT id, code, n FROM u ORDER BY id"));
        });
    }

    [Fact]
    public void DoUpdate_Where_CanSkipTheUpdate()
    {
        OnBoth(db =>
        {
            db.ExecuteSQL("INSERT INTO t VALUES (1, 'upd', 99) ON CONFLICT(id) DO UPDATE SET name = excluded.name WHERE n > 100");
            Assert.Equal("1|a|10;2|b|20", Dump(db, "SELECT id, name, n FROM t ORDER BY id"));

            db.ExecuteSQL("INSERT INTO t VALUES (1, 'upd', 99) ON CONFLICT(id) DO UPDATE SET name = excluded.name WHERE n = 10");
            Assert.Equal("1|upd|10;2|b|20", Dump(db, "SELECT id, name, n FROM t ORDER BY id"));
        });
    }

    [Fact]
    public void MultiRow_Upsert_UpdatesAndInsertsEachRow()
    {
        OnBoth(db =>
        {
            db.ExecuteSQL("INSERT INTO t VALUES (2, 'b2', 22), (3, 'c', 30) ON CONFLICT(id) DO UPDATE SET n = excluded.n");
            Assert.Equal("1|a|10;2|b|22;3|c|30", Dump(db, "SELECT id, name, n FROM t ORDER BY id"));
        });
    }

    [Fact]
    public void InsertOrIgnore_StillSkips_AndPlainInsertStillRaises()
    {
        OnBoth(db =>
        {
            db.ExecuteSQL("INSERT OR IGNORE INTO t VALUES (1, 'dup', 99)");
            Assert.Equal("1|a|10;2|b|20", Dump(db, "SELECT id, name, n FROM t ORDER BY id"));
            Assert.ThrowsAny<InvalidOperationException>(() => db.ExecuteSQL("INSERT INTO t VALUES (1, 'dup', 99)"));
        });
    }

    [Fact]
    public void DoUpdate_Returning_ReturnsUpdatedRow()
    {
        OnBoth(db =>
        {
            var rows = db.ExecuteQuery(
                "INSERT INTO t VALUES (1, 'upd', 99) ON CONFLICT(id) DO UPDATE SET name = excluded.name, n = excluded.n RETURNING id, name, n");

            Assert.Equal("1|upd|99", DumpRows(rows));
            Assert.Equal("1|upd|99;2|b|20", Dump(db, "SELECT id, name, n FROM t ORDER BY id"));
        });
    }

    [Fact]
    public void DoUpdate_Returning_StarReturnsTheWholeUpdatedRow()
    {
        OnBoth(db =>
        {
            var rows = db.ExecuteQuery(
                "INSERT INTO t VALUES (1, 'upd', 99) ON CONFLICT(id) DO UPDATE SET name = excluded.name RETURNING *");

            Assert.Equal("1|upd|10", DumpRows(rows));
        });
    }

    [Fact]
    public void DoUpdate_Returning_NoRowWhenWhereSkips()
    {
        OnBoth(db =>
        {
            var rows = db.ExecuteQuery(
                "INSERT INTO t VALUES (1, 'upd', 99) ON CONFLICT(id) DO UPDATE SET name = excluded.name WHERE n > 100 RETURNING *");

            Assert.Empty(rows);
            Assert.Equal("1|a|10;2|b|20", Dump(db, "SELECT id, name, n FROM t ORDER BY id"));
        });
    }

    [Fact]
    public void DoUpdate_ComplexSetExpressions_EvaluateOverExistingAndExcluded()
    {
        OnBoth(db =>
        {
            var rows = db.ExecuteQuery(
                "INSERT INTO t VALUES (1, 'upd', 99) ON CONFLICT(id) DO UPDATE SET " +
                "n = n + excluded.n, name = upper(excluded.name || '!') RETURNING id, name, n");

            Assert.Equal("1|UPD!|109", DumpRows(rows));
            Assert.Equal("1|UPD!|109;2|b|20", Dump(db, "SELECT id, name, n FROM t ORDER BY id"));
        });
    }

    [Fact]
    public void DoUpdate_ComplexSetCanUseTableQualifiedExistingColumn()
    {
        OnBoth(db =>
        {
            var rows = db.ExecuteQuery(
                "INSERT INTO t VALUES (1, 'upd', 99) ON CONFLICT(id) DO UPDATE SET n = t.n + 5 RETURNING n");

            Assert.Equal("15", DumpRows(rows));
        });
    }

    [Fact]
    public void DoUpdate_ComputedWhere_EvaluatesOverExistingAndExcluded()
    {
        OnBoth(db =>
        {
            var skipped = db.ExecuteQuery(
                "INSERT INTO t VALUES (1, 'upd', 99) ON CONFLICT(id) DO UPDATE SET n = excluded.n WHERE n + excluded.n > 1000 RETURNING id");
            Assert.Empty(skipped);

            var updated = db.ExecuteQuery(
                "INSERT INTO t VALUES (1, 'upd', 99) ON CONFLICT(id) DO UPDATE SET n = excluded.n WHERE n + excluded.n > 100 RETURNING id, n");
            Assert.Equal("1|99", DumpRows(updated));
        });
    }

    [Fact]
    public void DoUpdate_UpdatesChangesCount()
    {
        OnBoth(db =>
        {
            db.ExecuteSQL("INSERT INTO t VALUES (1, 'upd', 99) ON CONFLICT(id) DO UPDATE SET n = excluded.n");
            Assert.Equal("1", Dump(db, "SELECT changes()"));

            db.ExecuteSQL("INSERT INTO t VALUES (1, 'skip', 5) ON CONFLICT(id) DO UPDATE SET n = excluded.n WHERE n > 1000");
            Assert.Equal("0", Dump(db, "SELECT changes()"));
        });
    }

    [Fact]
    public void DoUpdate_ConflictTargetMustMatchTheUniqueConflict()
    {
        OnBoth(db =>
        {
            Assert.ThrowsAny<InvalidOperationException>(() =>
                db.ExecuteSQL("INSERT INTO u VALUES (9, 'x', 99) ON CONFLICT(id) DO UPDATE SET n = excluded.n"));
            Assert.Equal("1|x|10", Dump(db, "SELECT id, code, n FROM u ORDER BY id"));

            var rows = db.ExecuteQuery(
                "INSERT INTO u VALUES (9, 'x', 99) ON CONFLICT(code) DO UPDATE SET n = excluded.n RETURNING id, code, n");
            Assert.Equal("1|x|99", DumpRows(rows));
        });
    }

    [Fact]
    public void MultiRow_Upsert_Returning_IncludesInsertsAndUpdates()
    {
        OnBoth(db =>
        {
            var rows = db.ExecuteQuery(
                "INSERT INTO t VALUES (1, 'upd', 99), (3, 'c', 30) ON CONFLICT(id) DO UPDATE SET n = excluded.n RETURNING id, name, n");

            Assert.Equal("1|a|99;3|c|30", DumpRows(rows));
            Assert.Equal("1|a|99;2|b|20;3|c|30", Dump(db, "SELECT id, name, n FROM t ORDER BY id"));
        });
    }

    [Fact]
    public void InsertSelect_Upsert_Returning_ReturnsUpdatedRow()
    {
        OnBoth(db =>
        {
            var rows = db.ExecuteQuery(
                "INSERT INTO t SELECT 1, 'sel', 50 ON CONFLICT(id) DO UPDATE SET n = excluded.n RETURNING id, name, n");

            Assert.Equal("1|a|50", DumpRows(rows));
        });
    }
}
