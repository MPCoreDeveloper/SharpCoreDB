// <copyright file="PkAutoHashIndexRemovalTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// T013 (#1126) canaries for removing the redundant automatic hash index on primary-key columns: the PK
/// B-tree is authoritative, PK uniqueness/lookup/update/delete/reopen keep working, <c>FindByIndex</c> on
/// the PK column routes to the B-tree, an explicit <c>CREATE INDEX</c> on the PK column is still honoured
/// and droppable, and composite primary keys register no auto index either.
/// </summary>
public sealed class PkAutoHashIndexRemovalTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dir;

    public PkAutoHashIndexRemovalTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dir = Path.Combine(Path.GetTempPath(), $"SCDB_PkAutoIdx_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch { }
    }

    private Database Open() => (Database)_factory.Create(_dir, "pw", isReadOnly: false, config: new DatabaseConfig
    {
        NoEncryptMode = true,
    });

    private static Table TableOf(Database db, string name)
    {
        Assert.True(db.TryGetTable(name, out var table));
        return Assert.IsType<Table>(table);
    }

    private static Dictionary<string, object?> P(string name, object? value) => new() { [name] = value };

    [Fact]
    public void PrimaryKeyLookup_WithoutAutoHashIndex_KeepsParityUniquenessDmlAndReopen()
    {
        using (var db = Open())
        {
            db.ExecuteSQL("CREATE TABLE pk_t (id INTEGER PRIMARY KEY, name TEXT NOT NULL, value INTEGER)");
            db.Insert("pk_t", new Dictionary<string, object> { ["id"] = 1, ["name"] = "a", ["value"] = 10 });
            db.Insert("pk_t", new Dictionary<string, object> { ["id"] = 2, ["name"] = "b", ["value"] = 20 });
            db.Insert("pk_t", new Dictionary<string, object> { ["id"] = 3, ["name"] = "c", ["value"] = 30 });

            var table = TableOf(db, "pk_t");
            Assert.Equal(0, table.TotalRegisteredIndexes);
            Assert.Null(table.GetHashIndexStatistics("id"));

            var row = Assert.Single(db.ExecuteQuery("SELECT * FROM pk_t WHERE id = @id", P("@id", 2)));
            Assert.Equal("b", Convert.ToString(row["name"], CultureInfo.InvariantCulture));
            Assert.Null(table.GetHashIndexStatistics("id"));
            Assert.True(table.GetIndexUsage("pk_t_pkey").Seeks >= 1);

            var byIndex = table.FindByIndex("id", 3);
            Assert.Single(byIndex);
            Assert.Equal("c", Convert.ToString(byIndex[0]["name"], CultureInfo.InvariantCulture));

            db.ExecuteSQL("UPDATE pk_t SET value = 22 WHERE id = 2");
            Assert.Equal("b", Convert.ToString(
                Assert.Single(db.ExecuteQuery("SELECT name FROM pk_t WHERE id = @id", P("@id", 2)))["name"],
                CultureInfo.InvariantCulture));
            Assert.Equal(22, Convert.ToInt32(
                Assert.Single(db.ExecuteQuery("SELECT value FROM pk_t WHERE id = @id", P("@id", 2)))["value"],
                CultureInfo.InvariantCulture));

            var dup = Assert.Throws<InvalidOperationException>(() =>
                db.Insert("pk_t", new Dictionary<string, object> { ["id"] = 1, ["name"] = "dup", ["value"] = 99 }));
            Assert.Contains("UNIQUE constraint failed", dup.Message, StringComparison.OrdinalIgnoreCase);

            db.ExecuteSQL("DELETE FROM pk_t WHERE id = 1");
            Assert.Empty(db.ExecuteQuery("SELECT * FROM pk_t WHERE id = @id", P("@id", 1)));
            Assert.Equal(0, table.TotalRegisteredIndexes);
            db.Flush();
        }

        using (var reopened = Open())
        {
            var table = TableOf(reopened, "pk_t");
            Assert.Equal(0, table.TotalRegisteredIndexes);
            var row = Assert.Single(reopened.ExecuteQuery("SELECT * FROM pk_t WHERE id = @id", P("@id", 2)));
            Assert.Equal(22, Convert.ToInt32(row["value"], CultureInfo.InvariantCulture));
            Assert.Equal(2, reopened.ExecuteQuery("SELECT * FROM pk_t").Count);
            Assert.Single(table.FindByIndex("id", 3));
        }
    }

    [Fact]
    public void ExplicitIndexOnPrimaryKeyColumn_IsHonouredThenDroppableWithoutLosingLookup()
    {
        using var db = Open();
        db.ExecuteSQL("CREATE TABLE pk_explicit (id INTEGER PRIMARY KEY, name TEXT)");
        db.Insert("pk_explicit", new Dictionary<string, object> { ["id"] = 1, ["name"] = "a" });
        var table = TableOf(db, "pk_explicit");

        db.ExecuteSQL("CREATE INDEX ix_pk_explicit_id ON pk_explicit(id)");
        Assert.True(table.GetIndexLoadStatistics().ContainsKey("id"));

        db.ExecuteSQL("DROP INDEX ix_pk_explicit_id");
        Assert.Equal(0, table.TotalRegisteredIndexes);

        var row = Assert.Single(db.ExecuteQuery("SELECT * FROM pk_explicit WHERE id = @id", P("@id", 1)));
        Assert.Equal("a", Convert.ToString(row["name"], CultureInfo.InvariantCulture));
        Assert.Single(table.FindByIndex("id", 1));
        Assert.Equal(0, table.TotalRegisteredIndexes);
    }

    [Fact]
    public void UpdateOfBTreeCoveringIncludedColumn_WithNoHashIndexes_RefreshesPayload()
    {
        using var db = Open();
        db.ExecuteSQL("CREATE TABLE cover_t (id INTEGER PRIMARY KEY, a TEXT, n INTEGER)");
        db.ExecuteSQL("INSERT INTO cover_t (id, a, n) VALUES (1, 'x', 10), (2, 'y', 20)");
        db.ExecuteSQL("CREATE INDEX ix_cover_t_a ON cover_t(a) USING BTREE INCLUDE (n)");
        Assert.Equal(0, TableOf(db, "cover_t").TotalRegisteredIndexes);

        db.ExecuteSQL("UPDATE cover_t SET n = 0 WHERE id = 1");

        var values = db.ExecuteQuery("SELECT n FROM cover_t WHERE a BETWEEN 'x' AND 'y'")
            .Select(row => Convert.ToString(row["n"], CultureInfo.InvariantCulture))
            .ToArray();
        Assert.Equal(["0", "20"], values);
    }

    [Fact]
    public void CompositePrimaryKey_RegistersOnlyConstraintCandidateIndex_AndStillEnforcesUniqueness()
    {
        using var db = Open();
        db.ExecuteSQL("CREATE TABLE pairs (a INTEGER, b INTEGER, note TEXT, PRIMARY KEY (a, b))");
        db.Insert("pairs", new Dictionary<string, object> { ["a"] = 1, ["b"] = 1, ["note"] = "x" });
        db.Insert("pairs", new Dictionary<string, object> { ["a"] = 1, ["b"] = 2, ["note"] = "y" });
        var table = TableOf(db, "pairs");

        // The composite-constraint candidate index on the leading column is needed by the uniqueness
        // check; the hidden _rowid backing key still has no automatic hash index.
        Assert.Equal(1, table.TotalRegisteredIndexes);
        Assert.True(table.GetIndexLoadStatistics().ContainsKey("a"));
        Assert.Null(table.GetHashIndexStatistics("_rowid"));
        Assert.ThrowsAny<Exception>(() =>
            db.Insert("pairs", new Dictionary<string, object> { ["a"] = 1, ["b"] = 1, ["note"] = "dup" }));
        Assert.Equal(2, db.ExecuteQuery("SELECT * FROM pairs").Count);
    }
}
