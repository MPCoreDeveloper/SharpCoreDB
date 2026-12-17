// <copyright file="SingleFileQueryPlanCacheTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;
using Xunit;

/// <summary>
/// Single-file SELECT plan cache, span dispatch and guarded batch log (2026-12-17). Before the change
/// <see cref="SingleFileDatabase.ExecuteQuery"/> sent every statement through <c>SqlParser.ExecuteQuery(string, …)</c>
/// — a parameterised template took the AST path and reparsed with <c>EnhancedSqlParser</c> per call — and
/// <c>ExecuteSQL</c> upper-cased the whole statement on every dispatch. The plan now comes from
/// <see cref="SharpCoreDB.Services.QueryPlanCache"/> and the dispatch checks a trimmed span.
/// </summary>
public sealed class SingleFileQueryPlanCacheTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;

    public SingleFileQueryPlanCacheTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_SingleFilePlan_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dirPath);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, recursive: true); } catch { }
    }

#pragma warning disable CS0618 // SingleFileDatabase's obsolete ExecuteQuery overloads are the single-file API under test.
    private SingleFileDatabase CreateDb(string name = "db", bool planCache = true)
    {
        var db = (SingleFileDatabase)_factory.Create(
            Path.Combine(_dirPath, name + ".scdb"),
            "pw",
            isReadOnly: false,
            config: new DatabaseConfig { NoEncryptMode = true, EnableCompiledPlanCache = planCache });
        db.ExecuteSQL("CREATE TABLE docs (name TEXT NOT NULL, email TEXT, age INTEGER, score REAL, data TEXT)");
        db.ExecuteSQL("INSERT INTO docs (name, email, age, score, data) VALUES ('User0', 'user0@test.com', 20, 0.0, 'payload-0')");
        db.ExecuteSQL("INSERT INTO docs (name, email, age, score, data) VALUES ('User1', 'user1@test.com', 21, 1.5, 'payload-1')");
        return db;
    }

    [Fact]
    public void ExecuteQuery_ParameterizedPointLookup_AnswersAndSeesLaterInserts()
    {
        using var db = CreateDb();
        var parameters = new Dictionary<string, object?> { ["@name"] = "User0" };

        var first = db.ExecuteQuery("SELECT * FROM docs WHERE name = @name", parameters);
        var second = db.ExecuteQuery("SELECT * FROM docs WHERE name = @name", parameters);

        Assert.Equal("User0", Assert.Single(first)["name"]);
        Assert.Equal("User0", Assert.Single(second)["name"]);

        db.ExecuteSQL("INSERT INTO docs (name, email, age, score, data) VALUES ('User2', 'user2@test.com', 22, 2.5, 'payload-2')");
        parameters["@name"] = "User2";
        var third = db.ExecuteQuery("SELECT * FROM docs WHERE name = @name", parameters);
        Assert.Equal("User2", Assert.Single(third)["name"]);
    }

    [Fact]
    public void ExecuteQuery_ParameterizedAndLiteral_AgreeOnTheWholeRow()
    {
        using var db = CreateDb();
        var parameters = new Dictionary<string, object?> { ["@name"] = "User1" };

        var paramRows = db.ExecuteQuery("SELECT * FROM docs WHERE name = @name", parameters);
        var literalRows = db.ExecuteQuery("SELECT * FROM docs WHERE name = 'User1'");

        var paramRow = Assert.Single(paramRows);
        var literalRow = Assert.Single(literalRows);
        Assert.Equal(literalRow.Keys.OrderBy(k => k), paramRow.Keys.OrderBy(k => k));
        Assert.Equal("User1", paramRow["name"]);
        Assert.Equal("user1@test.com", paramRow["email"]);
        Assert.Equal(21, Convert.ToInt32(paramRow["age"]));
        Assert.Equal(1.5, Convert.ToDouble(paramRow["score"]));
        Assert.Equal("payload-1", paramRow["data"]);
    }

    [Fact]
    public void ExecuteQuery_SingleColumnProjection_AppliesToCachedPlan()
    {
        using var db = CreateDb();
        const string sql = "SELECT name FROM docs WHERE name = @name";
        var parameters = new Dictionary<string, object?> { ["@name"] = "User1" };

        _ = db.ExecuteQuery(sql, parameters);
        var row = Assert.Single(db.ExecuteQuery(sql, parameters));

        Assert.Equal(new[] { "name" }, row.Keys.ToArray());
        Assert.Equal("User1", row["name"]);
    }

    [Fact]
    public void ExecuteQuery_NonSimpleSelect_StillAnswersThroughTheCachedParts()
    {
        using var db = CreateDb();
        const string sql = "SELECT COUNT(*) AS cnt FROM docs";

        var first = db.ExecuteQuery(sql);
        var second = db.ExecuteQuery(sql);

        Assert.Equal(2L, Convert.ToInt64(Assert.Single(first)["cnt"]));
        Assert.Equal(2L, Convert.ToInt64(Assert.Single(second)["cnt"]));
    }

    [Fact]
    public void ExecuteQuery_WithPlanCacheDisabled_StillAnswersParameterized()
    {
        using var db = CreateDb("noplan", planCache: false);
        var parameters = new Dictionary<string, object?> { ["@name"] = "User0" };

        var rows = db.ExecuteQuery("SELECT * FROM docs WHERE name = @name", parameters);

        Assert.Equal("User0", Assert.Single(rows)["name"]);
    }

    [Fact]
    public void ExecuteSQL_Dispatch_IsCaseInsensitiveAndStillIgnoresTriggers()
    {
        using var db = CreateDb("lower");
        db.ExecuteSQL("create trigger trg after insert on docs begin select 1; end");
        db.ExecuteSQL("create table lower_t (id integer, label text)");
        db.ExecuteSQL("insert into lower_t (id, label) values (7, 'x')");

        var row = Assert.Single(db.ExecuteQuery("select * from lower_t"));
        Assert.Equal(7, Convert.ToInt32(row["id"]));
        Assert.Equal("x", Convert.ToString(row["label"]));
    }
#pragma warning restore CS0618
}
