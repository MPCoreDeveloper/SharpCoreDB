// <copyright file="LimitZeroIssue1165Tests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;

namespace SharpCoreDB.Tests.Storage;

/// <summary>
/// Issue #1165: <c>SELECT COUNT(*) ... LIMIT 0</c> returned one aggregate row instead of zero rows. The
/// <c>COUNT(*)</c> fast path ignored LIMIT/OFFSET entirely, and the simple-SELECT fast path skipped a zero LIMIT.
/// </summary>
public sealed class LimitZeroIssue1165Tests : IDisposable
{
    private const string Password = "Chaos-Test-Password-2026!";

    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb_issue1165_{Guid.NewGuid():N}");

    public LimitZeroIssue1165Tests()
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
            // Best-effort cleanup of the temp directory.
        }
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file-plaintext")]
    [InlineData("single-file-encrypted")]
    public async Task CountStar_LimitZero_ReturnsZeroRows(string mode)
    {
        var db = Open(mode);
        try
        {
            Seed(db);

            Assert.Empty(db.ExecuteQuery("SELECT COUNT(*) AS cnt FROM t LIMIT 0"));
            Assert.Empty(db.ExecuteQuery("SELECT COUNT(*) AS cnt FROM t LIMIT 0"));
            Assert.Empty(db.ExecuteQuery("SELECT COUNT(*) FROM t LIMIT 0"));
            Assert.Empty(db.ExecuteQuery("SELECT COUNT(*) AS cnt FROM t LIMIT 0 OFFSET 0"));
            Assert.Empty(db.ExecuteQuery("SELECT COUNT(*) AS cnt FROM t LIMIT 1 OFFSET 1"));
            Assert.Empty(db.ExecuteQuery("SELECT COUNT(*) AS cnt FROM t LIMIT 1, 0"));
            Assert.Empty(db.ExecuteQuery("SELECT COUNT(*) AS cnt FROM t WHERE id <= 3 LIMIT 0"));
            Assert.Empty(db.ExecuteQuery("SELECT COUNT(v) AS cnt FROM t LIMIT 0"));
            Assert.Empty(db.ExecuteQuery("SELECT SUM(id) AS s FROM t LIMIT 0"));
            Assert.Empty(db.ExecuteQuery("SELECT v, COUNT(*) AS n FROM t GROUP BY v LIMIT 0"));
            Assert.Empty(db.ExecuteQuery("SELECT COUNT(*) AS cnt FROM t a JOIN t b ON a.id = b.id LIMIT 0"));
        }
        finally
        {
            await db.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file-plaintext")]
    [InlineData("single-file-encrypted")]
    public async Task CountStar_PositiveOrNegativeLimit_ReturnsTheAggregateRow(string mode)
    {
        var db = Open(mode);
        try
        {
            Seed(db);

            Assert.Equal(5L, SingleCount(db, "SELECT COUNT(*) AS cnt FROM t LIMIT 1"));
            Assert.Equal(5L, SingleCount(db, "SELECT COUNT(*) AS cnt FROM t LIMIT -1"));
            Assert.Equal(5L, SingleCount(db, "SELECT COUNT(*) AS cnt FROM t LIMIT 2 OFFSET 0"));
            Assert.Equal(5L, SingleCount(db, "SELECT COUNT(*) AS cnt FROM t LIMIT 0, 1"));
            Assert.Equal(3L, SingleCount(db, "SELECT COUNT(*) AS cnt FROM t WHERE id <= 3 LIMIT 1"));
        }
        finally
        {
            await db.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file-plaintext")]
    [InlineData("single-file-encrypted")]
    public async Task SimpleSelect_LimitZero_ReturnsZeroRows(string mode)
    {
        var db = Open(mode);
        try
        {
            Seed(db);

            Assert.Empty(db.ExecuteQuery("SELECT id FROM t LIMIT 0"));
            Assert.Empty(db.ExecuteQuery("SELECT * FROM t LIMIT 0"));
            Assert.Empty(db.ExecuteQuery("SELECT id FROM t WHERE id = 1 LIMIT 0"));
            Assert.Empty(db.ExecuteQuery("SELECT * FROM t WHERE id = 1 LIMIT 0"));
            Assert.Equal(1, db.ExecuteQuery("SELECT id FROM t WHERE id = 1 LIMIT 1").Count);
            Assert.Equal(2, db.ExecuteQuery("SELECT id FROM t LIMIT 2").Count);
        }
        finally
        {
            await db.DisposeAsync();
        }
    }

    private static long SingleCount(IDatabase db, string sql)
    {
        var row = Assert.Single(db.ExecuteQuery(sql));
        return Convert.ToInt64(row["cnt"], CultureInfo.InvariantCulture);
    }

    private IDatabase Open(string mode)
    {
        var suffix = Guid.NewGuid().ToString("N");
        return mode switch
        {
            "single-file-plaintext" => _factory.Create(
                Path.Combine(_root, $"db_{suffix}.scdb"),
                Password,
                false,
                new DatabaseConfig { NoEncryptMode = true, EnableAtRestRecordEncryption = false }),
            "single-file-encrypted" => _factory.Create(Path.Combine(_root, $"db_{suffix}.scdb"), Password),
            _ => _factory.Create(Path.Combine(_root, $"db_{suffix}"), Password),
        };
    }

    private static void Seed(IDatabase db)
    {
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'a')");
        db.ExecuteSQL("INSERT INTO t VALUES (2, 'b')");
        db.ExecuteSQL("INSERT INTO t VALUES (3, 'c')");
        db.ExecuteSQL("INSERT INTO t VALUES (4, 'd')");
        db.ExecuteSQL("INSERT INTO t VALUES (5, 'e')");
    }
}
