// <copyright file="ReadPlanCacheTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;
using SharpCoreDB.Services;
using Xunit;

/// <summary>
/// READ path plan-cache key memoization and SELECT projection fast path (2026-12-17). The cache key is a
/// pure function of (normalized SQL, command type, parameter name, parameter type); the memoization must never
/// merge keys that differ in any of those, and the simple-SELECT projection must stay exact after the
/// <c>ExtractSelectClause</c> removal.
/// </summary>
public sealed class ReadPlanCacheTests : IDisposable
{
    private const string SelectSql = "SELECT * FROM docs WHERE name = @name";

    private readonly string _dirPath;
    private readonly Database _db;

    public ReadPlanCacheTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        var factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_ReadPlanCache_{Guid.NewGuid():N}");
        _db = (Database)factory.Create(_dirPath, "pw", isReadOnly: false, config: new DatabaseConfig
        {
            NoEncryptMode = true,
            AutoFixedWidthRecords = false,
            FixedWidthRecordLayout = false,
        });
        _db.ExecuteSQL("CREATE TABLE docs (name TEXT NOT NULL, email TEXT, age INTEGER, score REAL, data TEXT)");
        _db.ExecuteSQL("CREATE INDEX idx_docs_name ON docs(name)");

        var rows = new List<Dictionary<string, object>>(50);
        for (int i = 0; i < 50; i++)
        {
            rows.Add(new Dictionary<string, object>
            {
                ["name"] = $"User{i}",
                ["email"] = $"user{i}@test.com",
                ["age"] = 20 + (i % 60),
                ["score"] = i * 0.1,
                ["data"] = $"payload-{i}",
            });
        }

        _db.InsertBatch("docs", rows);
        _db.Flush();
    }

    public void Dispose()
    {
        try { _db.Dispose(); } catch { }
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, recursive: true); } catch { }
    }

    private static Dictionary<string, object?> One(string name, object? value) => new() { [name] = value };

    [Fact]
    public void GetOrAddPlan_SameSqlAndParameterType_ReturnsSameEntryForDifferentValues()
    {
        var first = _db.GetOrAddPlan(SelectSql, One("@name", "User0"), SqlCommandType.SELECT);
        var second = _db.GetOrAddPlan(SelectSql, One("@name", "User1"), SqlCommandType.SELECT);

        Assert.NotNull(first);
        Assert.Same(first, second);
    }

    [Fact]
    public void GetOrAddPlan_DifferentParameterShapeOrCommandType_ReturnsDistinctEntries()
    {
        var baseline = _db.GetOrAddPlan(SelectSql, One("@name", "User0"), SqlCommandType.SELECT);
        var differentType = _db.GetOrAddPlan(SelectSql, One("@name", 42), SqlCommandType.SELECT);
        var differentName = _db.GetOrAddPlan(SelectSql, One("@other", "User0"), SqlCommandType.SELECT);
        var differentCommand = _db.GetOrAddPlan(SelectSql, One("@name", "User0"), SqlCommandType.UPDATE);
        var noParameters = _db.GetOrAddPlan(SelectSql, null, SqlCommandType.SELECT);

        Assert.NotNull(baseline);
        Assert.NotSame(baseline, differentType);
        Assert.NotSame(baseline, differentName);
        Assert.NotSame(baseline, differentCommand);
        Assert.NotSame(baseline, noParameters);
    }

    [Fact]
    public void GetOrAddPlan_ManyDistinctShapes_ResetsMemoAndStillReturnsPlans()
    {
        for (int i = 0; i < 1_100; i++)
        {
            var entry = _db.GetOrAddPlan(
                $"SELECT * FROM docs WHERE name = @name -- shape {i}",
                One("@name", "User0"),
                SqlCommandType.SELECT);
            Assert.NotNull(entry);
        }

        var after = _db.GetOrAddPlan(SelectSql, One("@name", "User0"), SqlCommandType.SELECT);
        Assert.NotNull(after);
        Assert.Equal(SelectSql, after!.CachedPlan.Sql);
    }

    [Fact]
    public void QueryPlanCache_BuildKey_KeepsTheDocumentedKeyShape()
    {
        Assert.Equal("SELECT 1 WHERE a = @x|p:@x:String", QueryPlanCache.BuildKey("SELECT 1 WHERE a = @x", One("@x", "v")));
        Assert.Equal("SELECT 1 WHERE a = @x|p:@x:null", QueryPlanCache.BuildKey("SELECT 1 WHERE a = @x", One("@x", null)));
        Assert.Equal(
            "SELECT 1 WHERE a = @a AND b = @b|p:@a:Int32,@b:String",
            QueryPlanCache.BuildKey("SELECT 1 WHERE a = @a AND b = @b", new Dictionary<string, object?>
            {
                ["@b"] = "v",
                ["@a"] = 1,
            }));
    }

    [Fact]
    public void ExecuteQuery_CachedSelectStar_ReturnsTheWholeRow()
    {
        var parameters = One("@name", "User7");

        _ = _db.ExecuteQuery(SelectSql, parameters); // warm the plan + simple-select descriptor
        var rows = _db.ExecuteQuery(SelectSql, parameters);

        var row = Assert.Single(rows);
        // The scan carries the hidden _rowid column alongside the five table columns; the fast path must
        // keep returning the whole row (not a projected subset).
        Assert.True(row.Count >= 5);
        Assert.Equal("User7", row["name"]);
        Assert.Equal("user7@test.com", row["email"]);
        Assert.Equal(20 + (7 % 60), Convert.ToInt32(row["age"]));
        Assert.Equal("payload-7", row["data"]);
    }

    [Fact]
    public void ExecuteQuery_CachedSingleColumn_ProjectsOnlyThatColumn()
    {
        const string singleColumnSql = "SELECT name FROM docs WHERE name = @name";
        var parameters = One("@name", "User7");

        _ = _db.ExecuteQuery(singleColumnSql, parameters);
        var rows = _db.ExecuteQuery(singleColumnSql, parameters);

        var row = Assert.Single(rows);
        Assert.Equal(new[] { "name" }, row.Keys.ToArray());
        Assert.Equal("User7", row["name"]);
    }
}
