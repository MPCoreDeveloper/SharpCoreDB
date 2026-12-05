// <copyright file="SqliteMasterQueryTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using SharpCoreDB.Interfaces;
using SharpCoreDB.Server.Core;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Unit tests for <see cref="SqliteMasterQuery"/> — the catalog emulation behind issue #558 (projection, ORDER BY,
/// index rows and real DDL for <c>sqlite_master</c> over gRPC).
/// </summary>
public sealed class SqliteMasterQueryTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();
    private IDatabase _db = null!;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _db = _fixture.DatabaseRegistry!.GetDatabase("testdb")!.Database;
        await _fixture.ExecuteSetupSqlAsync("CREATE TABLE IF NOT EXISTS sm_probe (id INTEGER PRIMARY KEY, note TEXT)");
        await _fixture.ExecuteSetupSqlAsync("CREATE INDEX idx_sm_note ON sm_probe(note)");
    }

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Theory]
    [InlineData("SELECT * FROM sqlite_master", true)]
    [InlineData("select name from SQLITE_SCHEMA", true)]
    [InlineData("SELECT * FROM users", false)]
    [InlineData("", false)]
    public void IsSqliteMaster_DetectsCatalogQueries(string sql, bool expected) =>
        Assert.Equal(expected, SqliteMasterQuery.IsSqliteMaster(sql));

    [Fact]
    public void Select_Name_WithTypeTableFilter_ProjectsAndFilters()
    {
        var result = SqliteMasterQuery.Execute(_db, "SELECT name FROM sqlite_master WHERE type = 'table'");

        Assert.Equal(new[] { "name" }, result.Columns);
        Assert.Contains(result.Rows, row => row["name"]?.ToString() == "sm_probe");
    }

    [Fact]
    public void Select_Star_ReturnsFiveColumns()
    {
        var result = SqliteMasterQuery.Execute(_db, "SELECT * FROM sqlite_master");

        Assert.Equal(new[] { "type", "name", "tbl_name", "rootpage", "sql" }, result.Columns);
        Assert.NotEmpty(result.Rows);
    }

    [Fact]
    public void Select_Sql_ForTable_ReturnsRealDdl()
    {
        var result = SqliteMasterQuery.Execute(
            _db, "SELECT sql FROM sqlite_master WHERE type='table' AND name='sm_probe'");

        var ddl = result.Rows[0]["sql"]?.ToString() ?? string.Empty;
        Assert.Contains("CREATE TABLE", ddl);
        Assert.Contains("sm_probe", ddl);
        Assert.Contains("id", ddl);
    }

    [Fact]
    public void Select_Indexes_ReturnsIndexRow()
    {
        var result = SqliteMasterQuery.Execute(_db, "SELECT name FROM sqlite_master WHERE type='index'");

        Assert.Contains(result.Rows, row => row["name"]?.ToString() == "idx_sm_note");
    }

    [Fact]
    public void Select_NameLike_Filters()
    {
        var result = SqliteMasterQuery.Execute(
            _db, "SELECT name FROM sqlite_master WHERE type='table' AND name LIKE 'sm%'");

        Assert.NotEmpty(result.Rows);
        Assert.All(result.Rows, row => Assert.StartsWith("sm", row["name"]?.ToString() ?? string.Empty));
    }

    [Fact]
    public void Select_TblNameFilter_ReturnsRows()
    {
        var result = SqliteMasterQuery.Execute(_db, "SELECT name FROM sqlite_master WHERE tbl_name='sm_probe'");

        Assert.Contains(result.Rows, row => row["name"]?.ToString() == "sm_probe");
    }

    [Fact]
    public void Select_OrderByNameAscending_IsSorted()
    {
        var result = SqliteMasterQuery.Execute(_db, "SELECT name FROM sqlite_master ORDER BY name");
        var names = result.Rows.Select(row => row["name"]?.ToString() ?? string.Empty).ToList();

        Assert.Equal(names.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToList(), names);
    }

    [Fact]
    public void Select_OrderByNameDescending_IsSorted()
    {
        var result = SqliteMasterQuery.Execute(_db, "SELECT name FROM sqlite_master ORDER BY name DESC");
        var names = result.Rows.Select(row => row["name"]?.ToString() ?? string.Empty).ToList();

        Assert.Equal(names.OrderByDescending(name => name, StringComparer.OrdinalIgnoreCase).ToList(), names);
    }

    [Fact]
    public void Select_UnknownProjectionColumn_YieldsEmptyValue()
    {
        var result = SqliteMasterQuery.Execute(_db, "SELECT bogus FROM sqlite_master");

        Assert.Equal(new[] { "bogus" }, result.Columns);
        Assert.NotEmpty(result.Rows);
        Assert.All(result.Rows, row => Assert.Equal(string.Empty, row["bogus"]?.ToString()));
    }
}
