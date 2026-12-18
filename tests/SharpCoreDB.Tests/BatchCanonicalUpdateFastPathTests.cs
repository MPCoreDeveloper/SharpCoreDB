// <copyright file="BatchCanonicalUpdateFastPathTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests;

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Canaries for the canonical UPDATE classifier's session-127 fast paths: the span numeric-literal parse
/// (<c>SqlParser.TryParsePlainNumericLiteral</c>) and the per-batch shape memo (<c>UpdateShapeMemo</c> in
/// <c>Database.Batch.cs</c>). The fast paths must produce exactly what the text route produced: every
/// literal shape that is not a bare numeric body (NULL, hex, quoted text, a computed expression) keeps the
/// text route, and a batch that mixes tables, SET columns and WHERE columns must never answer one statement
/// with the previous statement's resolved shape.
/// </summary>
public sealed class BatchCanonicalUpdateFastPathTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_CanonUpd_{Guid.NewGuid():N}");

    public BatchCanonicalUpdateFastPathTests()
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

    private IDatabase Open() => _factory.Create(Path.Combine(_root, $"db_{Guid.NewGuid():N}"), "pw");

    private static string[] Rows(IDatabase db, string sql) =>
        [.. db.ExecuteQuery(sql).Select(r => string.Join(",", r.Values.Select(v => v is null or DBNull ? "NULL" : Convert.ToString(v, CultureInfo.InvariantCulture))))];

    [Fact]
    public void BatchUpdate_NumericLiteralShapes_ParseLikeTheTextRoute()
    {
        var db = Open();
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, score REAL, n INTEGER)");
            db.ExecuteSQL("INSERT INTO t (id, score, n) VALUES (1, 0, 0), (2, 0, 0), (3, 0, 0), (4, 0, 0), (5, 0, 0)");
            db.ExecuteBatchSQL([
                "UPDATE t SET score = 1.5 WHERE id = 1",      // plain decimal
                "UPDATE t SET score = -2.5 WHERE id = 2",     // signed decimal
                "UPDATE t SET score = 1e3 WHERE id = 3",      // exponent
                "UPDATE t SET n = 0x10 WHERE id = 4",         // hex literal: the text route rewrites it to 16
                "UPDATE t SET score = NULL WHERE id = 5",     // NULL
            ]);

            var rows = Rows(db, "SELECT id, score, n FROM t").Order().ToArray();
            Assert.Equal(["1,1.5,0", "2,-2.5,0", "3,1000,0", "4,0,16", "5,NULL,0"], rows);
        }
        finally { (db as IDisposable)?.Dispose(); }
    }

    [Fact]
    public void BatchUpdate_MixedShapesInOneBatch_DoNotLeakTheMemoisedShape()
    {
        var db = Open();
        try
        {
            db.ExecuteSQL("CREATE TABLE a (id INTEGER PRIMARY KEY, v INTEGER, w INTEGER)");
            db.ExecuteSQL("CREATE TABLE b (id INTEGER PRIMARY KEY, w INTEGER)");
            db.ExecuteSQL("INSERT INTO a (id, v, w) VALUES (1, 0, 0), (2, 0, 0)");
            db.ExecuteSQL("INSERT INTO b (id, w) VALUES (1, 0), (2, 0)");

            // Alternating tables, SET columns and WHERE columns force the memo to re-resolve nearly every
            // statement; a mis-keyed memo would answer one of them with the previous statement's table or
            // column and write the wrong cell (or miss the row).
            db.ExecuteBatchSQL([
                "UPDATE a SET v = 1 WHERE id = 1",
                "UPDATE b SET w = 2 WHERE id = 1",
                "UPDATE a SET w = 3 WHERE id = 2",
                "UPDATE b SET w = 4 WHERE id = 2",
                "UPDATE a SET v = 5 WHERE id = 2",
            ]);

            Assert.Equal(["1,1,0", "2,5,3"], Rows(db, "SELECT id, v, w FROM a").Order());
            Assert.Equal(["1,2", "2,4"], Rows(db, "SELECT id, w FROM b").Order());
        }
        finally { (db as IDisposable)?.Dispose(); }
    }

    [Fact]
    public void BatchUpdate_ComputedSetValueStillEvaluatesPerRow_AfterACanonicalStatement()
    {
        var db = Open();
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, n INTEGER)");
            db.ExecuteSQL("INSERT INTO t (id, n) VALUES (1, 10), (2, 20)");

            // The numeric fast path must reject `n + 1` (it is not a bare numeric body) and leave the
            // statement to the text route, which evaluates the expression per row.
            db.ExecuteBatchSQL([
                "UPDATE t SET n = 99 WHERE id = 1",
                "UPDATE t SET n = n + 1 WHERE id > 0",
            ]);

            Assert.Equal(["1,100", "2,21"], Rows(db, "SELECT id, n FROM t").Order());
        }
        finally { (db as IDisposable)?.Dispose(); }
    }
}
