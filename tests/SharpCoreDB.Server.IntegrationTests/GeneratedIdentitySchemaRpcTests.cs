// <copyright file="GeneratedIdentitySchemaRpcTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using SharpCoreDB.Server.Protocol;
using CoreDatabaseService = SharpCoreDB.Server.Core.DatabaseService;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Issue #874, the gRPC half of sections 3 and 4: <c>ColumnMetadata</c> had no field for a computed or an identity
/// column, and <c>create_table_script</c> dropped both clauses. Fields 12–18 now carry what the embedded
/// <see cref="SharpCoreDB.DataStructures.ColumnInfo"/> reports.
/// </summary>
public sealed class GeneratedIdentitySchemaRpcTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();
    private CoreDatabaseService _service = null!;
    private string _sessionId = null!;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _service = _fixture.CreateDatabaseService();
        _sessionId = _fixture.TestSessionId!;

        await _fixture.ExecuteSetupSqlAsync(
            "CREATE TABLE IF NOT EXISTS gen_items (id INTEGER PRIMARY KEY, qty INTEGER NOT NULL, price DECIMAL NOT NULL, " +
            "total DECIMAL GENERATED ALWAYS AS (qty * price) STORED, doubled INTEGER AS (qty * 2) VIRTUAL)");
        await _fixture.ExecuteSetupSqlAsync(
            "CREATE TABLE IF NOT EXISTS gen_gadgets (id INTEGER GENERATED ALWAYS AS IDENTITY (START WITH 100 INCREMENT BY 5) PRIMARY KEY, name TEXT)");
        await _fixture.ExecuteSetupSqlAsync(
            "CREATE TABLE IF NOT EXISTS gen_plain (id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT)");
    }

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public async Task GetSchema_ComputedColumns_ReportGenerationFields()
    {
        var table = await GetTableAsync("gen_items");

        var total = table.Columns.Single(c => c.Name == "total");
        Assert.True(total.IsGenerated);
        Assert.Equal("qty * price", total.GenerationExpression);
        Assert.Equal("STORED", total.GeneratedStorage);
        Assert.False(total.IsIdentity);

        var doubled = table.Columns.Single(c => c.Name == "doubled");
        Assert.True(doubled.IsGenerated);
        Assert.Equal("VIRTUAL", doubled.GeneratedStorage);

        var qty = table.Columns.Single(c => c.Name == "qty");
        Assert.False(qty.IsGenerated);
        Assert.Equal(string.Empty, qty.GenerationExpression);

        Assert.Contains("GENERATED ALWAYS AS (qty * price) STORED", table.CreateTableScript, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetSchema_IdentityColumn_ReportsIdentityFields_AndPlainAutoIncrementStaysDistinct()
    {
        var gadgets = await GetTableAsync("gen_gadgets");
        var id = gadgets.Columns.Single(c => c.Name == "id");
        Assert.True(id.IsIdentity);
        Assert.True(id.IsAutoIncrement);
        Assert.Equal("ALWAYS", id.IdentityGeneration);
        Assert.Equal(100, id.IdentityStart);
        Assert.Equal(5, id.IdentityIncrement);
        Assert.Contains("GENERATED ALWAYS AS IDENTITY (START WITH 100 INCREMENT BY 5)", gadgets.CreateTableScript, StringComparison.Ordinal);

        var plain = await GetTableAsync("gen_plain");
        var plainId = plain.Columns.Single(c => c.Name == "id");
        Assert.True(plainId.IsAutoIncrement);
        Assert.False(plainId.IsIdentity);
        Assert.Equal(string.Empty, plainId.IdentityGeneration);
        Assert.Equal(0, plainId.IdentityStart);
        Assert.Contains("AUTOINCREMENT", plain.CreateTableScript, StringComparison.Ordinal);
    }

    private async Task<TableSchema> GetTableAsync(string tableName)
    {
        var response = await _service.GetSchema(
            new SchemaRequest { SessionId = _sessionId, TableName = tableName, IncludeCreateTableScript = true },
            TestServerCallContext.Create());
        return Assert.Single(response.Tables);
    }
}
