// <copyright file="QueryResultColumnsTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Server.IntegrationTests;

using SharpCoreDB.Server.Core;

/// <summary>
/// The column list of a query result must not depend on whether the result happens to hold rows.
/// </summary>
/// <remarks>
/// A studio builds its grid from the column list. Both protocol surfaces used to read the columns from row 0, so a
/// filter that matched nothing answered with no columns at all and the grid rendered header-less — indistinguishable
/// from a broken query. <see cref="QueryResultColumns"/> resolves an empty result set from the statement's projection
/// and the live schema instead.
/// </remarks>
public sealed class QueryResultColumnsTests(TestServerFixture fixture) : IClassFixture<TestServerFixture>
{
    private readonly TestServerFixture _fixture = fixture;

    [Fact]
    public void Resolve_EmptyResultSet_ReportsTheProjectionWithRealTypes()
    {
        // Arrange
        var database = GetDatabase();
        database.ExecuteSQL("CREATE TABLE columns_probe (id INT PRIMARY KEY, title TEXT, price DOUBLE)");

        // Act — the rows the caller materialised for "nothing matched".
        var columns = QueryResultColumns.Resolve(
            "SELECT id, title, price FROM columns_probe WHERE price > 1000",
            database,
            []);

        // Assert
        Assert.Equal(["id", "title", "price"], columns.Select(static c => c.Name));
        Assert.Equal(["Int32", "String", "Double"], columns.Select(static c => c.ClrType));
    }

    [Fact]
    public void Resolve_EmptyResultSetWithStar_ExpandsTheTableSchema()
    {
        // Arrange
        var database = GetDatabase();
        database.ExecuteSQL("CREATE TABLE columns_probe_star (id INT PRIMARY KEY, title TEXT)");

        // Act
        var columns = QueryResultColumns.Resolve(
            "SELECT * FROM columns_probe_star WHERE id = 999",
            database,
            []);

        // Assert
        Assert.Equal(["id", "title"], columns.Select(static c => c.Name));
    }

    [Fact]
    public void Resolve_EmptyResultSetWithAliasAndExpression_UsesTheOutputNames()
    {
        // Arrange
        var database = GetDatabase();
        database.ExecuteSQL("CREATE TABLE columns_probe_expr (id INT PRIMARY KEY, title TEXT)");

        // Act
        var columns = QueryResultColumns.Resolve(
            "SELECT id AS ident, UPPER(title) AS shout FROM columns_probe_expr WHERE id = -1",
            database,
            []);

        // Assert — SQLite names an aliased projection by its alias, and so does the engine.
        Assert.Equal(["ident", "shout"], columns.Select(static c => c.Name));
    }

    [Fact]
    public void Resolve_WithRows_UsesTheRowKeysAndTheirRuntimeTypes()
    {
        // Arrange
        var database = GetDatabase();
        var rows = new List<Dictionary<string, object>>
        {
            new(StringComparer.OrdinalIgnoreCase)
            {
                ["id"] = 7,
                ["title"] = "engine internals",
            },
        };

        // Act — a non-empty result set must keep describing exactly what the rows carry.
        var columns = QueryResultColumns.Resolve("SELECT id, title FROM anywhere", database, rows);

        // Assert
        Assert.Equal(["id", "title"], columns.Select(static c => c.Name));
        Assert.Equal(["Int32", "String"], columns.Select(static c => c.ClrType));
    }

    private SharpCoreDB.Interfaces.IDatabase GetDatabase()
    {
        var instance = _fixture.DatabaseRegistry!.GetDatabase("testdb")
            ?? throw new InvalidOperationException("The fixture did not register its test database.");

        return instance.Database;
    }
}
