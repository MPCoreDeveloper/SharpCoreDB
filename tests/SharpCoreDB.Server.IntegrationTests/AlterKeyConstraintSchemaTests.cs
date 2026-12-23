// <copyright file="AlterKeyConstraintSchemaTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using SharpCoreDB.Server.Protocol;
using CoreDatabaseService = SharpCoreDB.Server.Core.DatabaseService;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Issue #874 follow-up, the server half: a UNIQUE, PRIMARY KEY or FOREIGN KEY added by <c>ALTER TABLE … ADD CONSTRAINT
/// name …</c> is reported under its declared name by the gRPC <c>GetSchema</c> RPC and by the PostgreSQL-wire catalog
/// (<c>pg_constraint.conname</c> / <c>contype</c>), and a dropped one disappears from both.
/// </summary>
public sealed class AlterKeyConstraintSchemaTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();
    private CoreDatabaseService _service = null!;
    private string _sessionId = null!;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _service = _fixture.CreateDatabaseService();
        _sessionId = _fixture.TestSessionId!;

        await _fixture.ExecuteSetupSqlAsync("CREATE TABLE IF NOT EXISTS alt_parent (pid INTEGER, code TEXT)");
        await _fixture.ExecuteSetupSqlAsync("CREATE TABLE IF NOT EXISTS alt_child (id INTEGER PRIMARY KEY, pid INTEGER, note TEXT)");
        await _fixture.ExecuteSetupSqlAsync("ALTER TABLE alt_parent ADD CONSTRAINT pk_alt_parent PRIMARY KEY (pid)");
        await _fixture.ExecuteSetupSqlAsync("ALTER TABLE alt_parent ADD CONSTRAINT uq_alt_code UNIQUE (code)");
        await _fixture.ExecuteSetupSqlAsync(
            "ALTER TABLE alt_child ADD CONSTRAINT fk_alt_parent FOREIGN KEY (pid) REFERENCES alt_parent ON DELETE CASCADE");
        await _fixture.ExecuteSetupSqlAsync("ALTER TABLE alt_child ADD CONSTRAINT uq_alt_note UNIQUE (note)");
        await _fixture.ExecuteSetupSqlAsync("ALTER TABLE alt_child DROP CONSTRAINT uq_alt_note");
    }

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public async Task GetSchema_AlterAddedConstraints_AreReportedUnderTheirDeclaredNames()
    {
        var parent = await GetTableAsync("alt_parent");
        var primaryKey = Assert.Single(parent.Constraints, c => c.Type == ConstraintType.PrimaryKey);
        Assert.Equal("pk_alt_parent", primaryKey.Name);
        Assert.Equal(new[] { "pid" }, primaryKey.Columns);
        Assert.Equal("uq_alt_code", Assert.Single(parent.Constraints, c => c.Type == ConstraintType.Unique).Name);

        var child = await GetTableAsync("alt_child");
        var foreignKey = Assert.Single(child.Constraints, c => c.Type == ConstraintType.ForeignKey);
        Assert.Equal("fk_alt_parent", foreignKey.Name);
        Assert.Equal("alt_parent", foreignKey.ReferencedTable);
        Assert.Equal("pk_alt_parent", foreignKey.ReferencedConstraint);
        Assert.Equal("CASCADE", foreignKey.OnDelete);
        Assert.DoesNotContain(child.Constraints, c => c.Type == ConstraintType.Unique);
        Assert.Contains("CONSTRAINT fk_alt_parent FOREIGN KEY", child.CreateTableScript, StringComparison.Ordinal);
    }

    [Fact]
    public void PgConstraint_AlterAddedConstraints_AreReportedUnderTheirDeclaredNames()
    {
        var service = _fixture.GetPgCatalogService();
        var db = _fixture.DatabaseRegistry!.GetDatabase("testdb")!.Database;

        Assert.True(service.TryHandleCatalogQuery(
            """
            SELECT con.conname, con.contype
            FROM pg_constraint con
            JOIN pg_class c ON c.oid = con.conrelid
            WHERE c.relname IN ('alt_parent', 'alt_child')
            ORDER BY con.conname
            """,
            db, "testdb", "admin", out var rows, out _));

        Assert.Contains(rows, r => r["conname"]?.ToString() == "pk_alt_parent" && r["contype"]?.ToString() == "p");
        Assert.Contains(rows, r => r["conname"]?.ToString() == "uq_alt_code" && r["contype"]?.ToString() == "u");
        Assert.Contains(rows, r => r["conname"]?.ToString() == "fk_alt_parent" && r["contype"]?.ToString() == "f");
        Assert.DoesNotContain(rows, r => r["conname"]?.ToString() == "uq_alt_note");
    }

    private async Task<TableSchema> GetTableAsync(string name)
    {
        var response = await _service.GetSchema(
            new SchemaRequest { SessionId = _sessionId, TableName = name, IncludeConstraints = true, IncludeCreateTableScript = true },
            TestServerCallContext.Create());
        return Assert.Single(response.Tables);
    }
}
