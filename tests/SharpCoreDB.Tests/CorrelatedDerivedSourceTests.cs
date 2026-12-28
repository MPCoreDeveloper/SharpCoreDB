// <copyright file="CorrelatedDerivedSourceTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// The query shapes a PostgreSQL client tool's catalog reads take once the server rewrites them over catalog rows:
/// <c>CAST(x.col AS type)</c> over a derived table, and a correlated scalar subquery whose derived table, join
/// condition or recursive CTE reads the enclosing row. Each was refused, and a single-file database reported no index.
/// </summary>
public sealed class CorrelatedDerivedSourceTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root;

    public CorrelatedDerivedSourceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"correlated_derived_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
            // Best effort.
        }
    }

    public static TheoryData<bool> Layouts => [false, true];

    private IDatabase Create(bool singleFile)
    {
        var db = _factory.Create(Path.Combine(_root, $"{Guid.NewGuid():N}{(singleFile ? ".scdb" : string.Empty)}"), "test123");
        db.ExecuteSQL("CREATE TABLE owners (id INTEGER PRIMARY KEY, name TEXT, keys TEXT)");
        db.ExecuteSQL("CREATE TABLE attrs (rel INTEGER, num INTEGER, attname TEXT)");
        db.ExecuteSQL("INSERT INTO owners VALUES (1, 'orders', '2 1 '), (2, 'items', '1 ')");
        db.ExecuteSQL("INSERT INTO attrs VALUES (1, 1, 'id'), (1, 2, 'customer_id'), (2, 1, 'sku')");
        return db;
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void Cast_OfAQualifiedColumn_OverADerivedTable(bool singleFile)
    {
        var db = Create(singleFile);

        var rows = db.ExecuteQuery("SELECT CAST(o.id AS text) AS t FROM (SELECT id FROM owners) o ORDER BY o.id");

        Assert.Equal(["1", "2"], rows.Select(static r => r["t"]).Cast<string>());
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void Cast_WithATypeModifier_AndAMultiWordType(bool singleFile)
    {
        var db = Create(singleFile);

        var rows = db.ExecuteQuery(
            "SELECT CAST(o.name AS varchar(3)) AS v, CAST(o.id AS double precision) AS d FROM (SELECT * FROM owners) AS o WHERE o.id = 1");

        Assert.Equal("orders", rows[0]["v"]);
        Assert.Equal(1.0, Convert.ToDouble(rows[0]["d"], System.Globalization.CultureInfo.InvariantCulture));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void CorrelatedSubquery_JoinConditionReadsTheEnclosingRow(bool singleFile)
    {
        var db = Create(singleFile);

        var rows = db.ExecuteQuery(
            "SELECT o.name, (SELECT GROUP_CONCAT(a.attname, ',') FROM (SELECT 1 AS num UNION ALL SELECT 2) k " +
            "JOIN attrs a ON a.rel = o.id AND a.num = k.num) AS cols FROM owners o ORDER BY o.id");

        Assert.Equal("id,customer_id", rows[0]["cols"]);
        Assert.Equal("sku", rows[1]["cols"]);
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void CorrelatedSubquery_RecursiveCteSplitsTheEnclosingRowsValue(bool singleFile)
    {
        var db = Create(singleFile);

        // How the server expands unnest(con.conkey) WITH ORDINALITY: a recursive CTE over the enclosing row's list.
        var rows = db.ExecuteQuery(
            "SELECT o.name, (SELECT GROUP_CONCAT(_v, ',') FROM (SELECT a.attname AS _v FROM " +
            "(WITH RECURSIVE u AS (SELECT 1 AS ord, (o.keys) AS rest UNION ALL " +
            "SELECT ord + 1, substr(rest, instr(rest, ' ') + 1) FROM u WHERE length(rest) > 1) " +
            "SELECT substr(rest, 1, instr(rest, ' ') - 1) AS n, ord AS o FROM u WHERE length(rest) > 1) AS k " +
            "JOIN attrs a ON a.rel = o.id AND a.num = k.n ORDER BY k.o) AS arr) AS cols FROM owners o ORDER BY o.id");

        Assert.Equal("customer_id,id", rows[0]["cols"]);
        Assert.Equal("sku", rows[1]["cols"]);
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void CorrelatedSubquery_DerivedTableReadsTheEnclosingRow(bool singleFile)
    {
        var db = Create(singleFile);

        var rows = db.ExecuteQuery(
            "SELECT o.id, (SELECT COUNT(*) FROM (SELECT attname FROM attrs WHERE rel = o.id) d) AS n FROM owners o ORDER BY o.id");

        Assert.Equal([2L, 1L], rows.Select(static r => Convert.ToInt64(r["n"], System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void CorrelatedSubquery_WindowFunctionInItsDerivedTable_KeepsItsValue(bool singleFile)
    {
        var db = Create(singleFile);

        // The derived table reads the enclosing row; its window value used to be NULL on the merged row.
        var rows = db.ExecuteQuery(
            "SELECT o.id, (SELECT MAX(n) FROM (SELECT COUNT(*) OVER (PARTITION BY rel) AS n FROM attrs WHERE rel = o.id) d) AS most " +
            "FROM owners o ORDER BY o.id");

        Assert.Equal([2L, 1L], rows.Select(static r => Convert.ToInt64(r["most"], System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void GetIndexes_ReportsTheKeyAndADeclaredIndex(bool singleFile)
    {
        var db = Create(singleFile);
        db.ExecuteSQL("CREATE INDEX ix_attrs_rel ON attrs (rel)");
        db.ExecuteSQL("CREATE UNIQUE INDEX ux_owners_name ON owners (name)");

        var metadata = Assert.IsAssignableFrom<IMetadataProvider>(db);

        var owners = metadata.GetIndexes("owners");

        // Issue #1061: the key's own index is named <table>_pkey on both layouts.
        Assert.Contains(owners, static i => i.Name == "owners_pkey" && i.Column == "id" && i.IsPrimaryKey && i.IsUnique);
        Assert.Contains(owners, static i => i.Name == "ux_owners_name" && i.Column == "name" && i.IsUnique && !i.IsPrimaryKey);
        Assert.Contains(metadata.GetIndexes("attrs"), static i => i.Name == "ix_attrs_rel" && i.Column == "rel" && !i.IsUnique);
        Assert.Empty(metadata.GetIndexes("no_such_table"));
    }
}
