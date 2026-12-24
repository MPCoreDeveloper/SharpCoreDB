// <copyright file="SqlProjectionTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using SharpCoreDB.Interfaces;
using SharpCoreDB.Server.Core;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Unit tests for <see cref="SqlProjection"/> — the projection/type resolver behind issues #554 (zero-row
/// results carry their projection) and #556 (real column types).
/// </summary>
public sealed class SqlProjectionTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();
    private IDatabase _db = null!;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _db = _fixture.DatabaseRegistry!.GetDatabase("testdb")!.Database;
        await _fixture.ExecuteSetupSqlAsync("CREATE TABLE IF NOT EXISTS proj_users (id INTEGER, name TEXT, age INTEGER)");
        await _fixture.ExecuteSetupSqlAsync("CREATE TABLE IF NOT EXISTS proj_orders (id INTEGER, user_id INTEGER, total DECIMAL)");
    }

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public void Parse_SimpleList_ReturnsNamesAndTable()
    {
        var resolved = SqlProjection.Parse("SELECT id, name FROM proj_users", _db);
        Assert.Equal(new[] { "id", "name" }, resolved.Names);
        Assert.Equal("proj_users", resolved.Table);
    }

    // ========================================
    // Issue #902: schema typing across joins and the known aggregates
    // ========================================

    [Fact]
    public void ResolveSchemaTypes_InnerJoin_ResolvesQualifiedAndUnqualifiedColumns_AndSkipsAmbiguous()
    {
        var types = SqlProjection.ResolveSchemaTypes(
            "SELECT u.name, o.total, total AS t, o.id AS order_id, id FROM proj_users u JOIN proj_orders o ON o.user_id = u.id",
            _db);

        var nameType = ColumnType("proj_users", "name");
        var totalType = ColumnType("proj_orders", "total");
        Assert.Equal(nameType, types["name"]);
        Assert.Equal(totalType, types["total"]);
        Assert.Equal(totalType, types["t"]);
        Assert.Equal(ColumnType("proj_orders", "id"), types["order_id"]);

        // `id` exists in both sources: ambiguous, so it is left out and typed from the row values instead.
        Assert.False(types.ContainsKey("id"));
    }

    [Fact]
    public void ResolveSchemaTypes_LeftJoinAndCommaJoin_ResolveTheirSources()
    {
        var left = SqlProjection.ResolveSchemaTypes(
            "SELECT u.age, o.total FROM proj_users u LEFT JOIN proj_orders o ON o.user_id = u.id", _db);
        Assert.Equal(ColumnType("proj_users", "age"), left["age"]);
        Assert.Equal(ColumnType("proj_orders", "total"), left["total"]);

        var comma = SqlProjection.ResolveSchemaTypes(
            "SELECT u.name, o.total FROM proj_users u, proj_orders o WHERE o.user_id = u.id", _db);
        Assert.Equal(ColumnType("proj_users", "name"), comma["name"]);
        Assert.Equal(ColumnType("proj_orders", "total"), comma["total"]);
    }

    [Fact]
    public void ResolveSchemaTypes_AliasedStar_ExpandsTheNamedSource()
    {
        var types = SqlProjection.ResolveSchemaTypes(
            "SELECT u.*, o.total FROM proj_users u LEFT JOIN proj_orders o ON o.user_id = u.id", _db);

        Assert.Equal(ColumnType("proj_users", "id"), types["id"]);
        Assert.Equal(ColumnType("proj_users", "name"), types["name"]);
        Assert.Equal(ColumnType("proj_users", "age"), types["age"]);
        Assert.Equal(ColumnType("proj_orders", "total"), types["total"]);
    }

    [Fact]
    public void ResolveSchemaTypes_CountMinMax_UseTheKnownAggregateTypes()
    {
        var types = SqlProjection.ResolveSchemaTypes(
            "SELECT COUNT(*) AS n, COUNT(o.id), MAX(o.total) AS biggest, MIN(u.age) FROM proj_users u JOIN proj_orders o ON o.user_id = u.id",
            _db);

        Assert.Equal(nameof(SharpCoreDB.DataType.Long), types["n"]);
        Assert.Equal(nameof(SharpCoreDB.DataType.Long), types["COUNT(o.id)"]);
        Assert.Equal(ColumnType("proj_orders", "total"), types["biggest"]);
        Assert.Equal(ColumnType("proj_users", "age"), types["MIN(u.age)"]);
    }

    [Fact]
    public void ResolveSchemaTypes_SingleTable_IsUnchanged()
    {
        var types = SqlProjection.ResolveSchemaTypes("SELECT id, name AS n FROM proj_users", _db);
        Assert.Equal(ColumnType("proj_users", "id"), types["id"]);
        Assert.Equal(ColumnType("proj_users", "name"), types["n"]);
    }

    private string ColumnType(string table, string column) =>
        _db.GetColumns(table).Single(c => c.Name == column).DataType;

    [Fact]
    public void Parse_Star_ExpandsFromSchema()
    {
        var resolved = SqlProjection.Parse("SELECT * FROM proj_users", _db);
        Assert.Equal(new[] { "id", "name", "age" }, resolved.Names);
    }

    [Fact]
    public void Parse_TableStar_ExpandsFromSchema()
    {
        var resolved = SqlProjection.Parse("SELECT proj_users.* FROM proj_users", _db);
        Assert.Equal(new[] { "id", "name", "age" }, resolved.Names);
    }

    [Fact]
    public void Parse_Distinct_IsIgnored()
    {
        var resolved = SqlProjection.Parse("SELECT DISTINCT id FROM proj_users", _db);
        Assert.Equal(new[] { "id" }, resolved.Names);
    }

    [Fact]
    public void Parse_Alias_UsesAlias()
    {
        var resolved = SqlProjection.Parse("SELECT id AS user_id FROM proj_users", _db);
        Assert.Equal(new[] { "user_id" }, resolved.Names);
    }

    [Fact]
    public void Parse_Expression_NoAlias_UsesExpressionText()
    {
        var resolved = SqlProjection.Parse("SELECT COUNT(*) FROM proj_users", _db);
        Assert.Equal(new[] { "COUNT(*)" }, resolved.Names);
    }

    [Fact]
    public void Parse_NonSelect_ReturnsEmpty()
    {
        var resolved = SqlProjection.Parse("INSERT INTO proj_users VALUES (1, 'a', 2)", _db);
        Assert.Empty(resolved.Names);
        Assert.Null(resolved.Table);
    }

    [Fact]
    public void Parse_SelectWithoutFrom_ReturnsLiteralNames()
    {
        var resolved = SqlProjection.Parse("SELECT 1", _db);
        Assert.Equal(new[] { "1" }, resolved.Names);
        Assert.Null(resolved.Table);
    }

    [Fact]
    public void SplitTopLevel_RespectsParensAndQuotes()
    {
        var parts = SqlProjection.SplitTopLevel("a, func(c, d), 'e,f', [g,h]", ',')
            .Select(part => part.Trim())
            .ToArray();
        Assert.Equal(new[] { "a", "func(c, d)", "'e,f'", "[g,h]" }, parts);
    }

    [Fact]
    public void FindTopLevelKeyword_SkipsNestedFrom()
    {
        Assert.Equal("SELECT a ".Length, SqlProjection.FindTopLevelKeyword("SELECT a FROM (SELECT 1 FROM x) t", "FROM"));
    }

    [Fact]
    public void FindTopLevelKeyword_NotFound_ReturnsMinusOne()
    {
        Assert.Equal(-1, SqlProjection.FindTopLevelKeyword("SELECT 1", "WHERE"));
    }

    [Fact]
    public void TryGetSelectList_ExtractsListAndFrom()
    {
        Assert.True(SqlProjection.TryGetSelectList("SELECT a, b FROM t", out var list, out var from));
        Assert.Equal("a, b ", list);
        Assert.Equal(" t", from);
        Assert.False(SqlProjection.TryGetSelectList("UPDATE t SET x = 1", out _, out _));
    }

    [Fact]
    public void ParseOutputName_HandlesAliasDottedQuotedAndExpression()
    {
        Assert.Equal("x", SqlProjection.ParseOutputName("id AS x"));
        Assert.Equal("col", SqlProjection.ParseOutputName("t.col"));
        Assert.Equal("quoted", SqlProjection.ParseOutputName("\"quoted\""));
        Assert.Equal("a + b", SqlProjection.ParseOutputName("a + b"));
    }

    [Fact]
    public void ClrToDataType_MapsEverySupportedClrType()
    {
        Assert.Equal(SharpCoreDB.DataType.Integer, SqlProjection.ClrToDataType(1));
        Assert.Equal(SharpCoreDB.DataType.Integer, SqlProjection.ClrToDataType((short)1));
        Assert.Equal(SharpCoreDB.DataType.Long, SqlProjection.ClrToDataType(1L));
        Assert.Equal(SharpCoreDB.DataType.Real, SqlProjection.ClrToDataType(1.0));
        Assert.Equal(SharpCoreDB.DataType.Real, SqlProjection.ClrToDataType(1.0f));
        Assert.Equal(SharpCoreDB.DataType.Decimal, SqlProjection.ClrToDataType(1m));
        Assert.Equal(SharpCoreDB.DataType.Boolean, SqlProjection.ClrToDataType(true));
        Assert.Equal(SharpCoreDB.DataType.DateTime, SqlProjection.ClrToDataType(DateTime.UtcNow));
        Assert.Equal(SharpCoreDB.DataType.Guid, SqlProjection.ClrToDataType(Guid.NewGuid()));
        Assert.Equal(SharpCoreDB.DataType.Blob, SqlProjection.ClrToDataType(new byte[] { 1 }));
        Assert.Equal(SharpCoreDB.DataType.Vector, SqlProjection.ClrToDataType(new float[] { 1f }));
        Assert.Equal(SharpCoreDB.DataType.String, SqlProjection.ClrToDataType("s"));
        Assert.Equal(SharpCoreDB.DataType.String, SqlProjection.ClrToDataType(null));
    }

    [Fact]
    public void InferDataType_UsesValueThenSchemaThenString()
    {
        var rows = new List<Dictionary<string, object>> { new() { ["score"] = 1.5 } };
        Assert.Equal(SharpCoreDB.DataType.Real, SqlProjection.InferDataType(_db, "proj_users", "score", rows));

        Assert.Equal(SharpCoreDB.DataType.Integer,
            SqlProjection.InferDataType(_db, "proj_users", "age", Array.Empty<Dictionary<string, object>>()));

        Assert.Equal(SharpCoreDB.DataType.String,
            SqlProjection.InferDataType(_db, null, "unknown", Array.Empty<Dictionary<string, object>>()));
    }
}
