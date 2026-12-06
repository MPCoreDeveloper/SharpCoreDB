// <copyright file="SchemaRpcTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using Grpc.Core;
using SharpCoreDB.Server.Protocol;
using CoreDatabaseService = SharpCoreDB.Server.Core.DatabaseService;
using ProtoDataType = SharpCoreDB.Server.Protocol.DataType;
using ProtoIndexType = SharpCoreDB.Server.Protocol.IndexType;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Issue #546, the gRPC half: <c>GetSchema</c> was declared in <c>sharpcoredb.proto</c> but had no server
/// implementation, so a gRPC client could not discover tables, columns, primary keys or unique constraints —
/// the embedded <see cref="SharpCoreDB.Interfaces.IMetadataProvider"/> contract answered them while the server
/// answered UNIMPLEMENTED.
/// <para>
/// These cases run the reporter's shape end to end: DDL through the server, then the schema RPC, asserting the
/// same key identity the embedded contract reports (directory storage, the mode the reporter uses).
/// </para>
/// </summary>
public sealed class SchemaRpcTests : IAsyncLifetime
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
            "CREATE TABLE IF NOT EXISTS people (id INTEGER PRIMARY KEY, name TEXT NOT NULL, email TEXT UNIQUE, age INTEGER)");
        await _fixture.ExecuteSetupSqlAsync("CREATE INDEX IF NOT EXISTS ix_people_age ON people(age)");
    }

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public async Task GetSchema_ReturnsTablesAndColumnsWithTheirOrdinals()
    {
        var response = await _service.GetSchema(
            new SchemaRequest { SessionId = _sessionId },
            TestServerCallContext.Create());

        var table = Assert.Single(response.Tables, t => t.Name == "people");

        Assert.Equal(new[] { "id", "name", "email", "age" }, table.Columns.Select(c => c.Name));
        Assert.Equal(ProtoDataType.Integer, table.Columns[0].Type);
        Assert.Equal(ProtoDataType.String, table.Columns[1].Type);
        Assert.False(table.Columns[1].Nullable, "name is NOT NULL");
        Assert.True(table.Columns[2].Nullable);
    }

    [Fact]
    public async Task GetSchema_WithTableName_ReturnsOnlyThatTable()
    {
        await _fixture.ExecuteSetupSqlAsync("CREATE TABLE IF NOT EXISTS notes (body TEXT)");

        var response = await _service.GetSchema(
            new SchemaRequest { SessionId = _sessionId, TableName = "people" },
            TestServerCallContext.Create());

        Assert.Equal("people", Assert.Single(response.Tables).Name);
        Assert.Empty(response.Indexes);
    }

    [Fact]
    public async Task GetSchema_WithUnknownTable_ReturnsNoTables()
    {
        var response = await _service.GetSchema(
            new SchemaRequest { SessionId = _sessionId, TableName = "does_not_exist" },
            TestServerCallContext.Create());

        Assert.Empty(response.Tables);
    }

    [Fact]
    public async Task GetSchema_WithoutFlags_ReportsNoConstraintsOrIndexes()
    {
        var response = await _service.GetSchema(
            new SchemaRequest { SessionId = _sessionId, TableName = "people" },
            TestServerCallContext.Create());

        var table = Assert.Single(response.Tables);
        Assert.Empty(table.Constraints);
        Assert.Empty(response.Indexes);
    }

    [Fact]
    public async Task GetSchema_WithConstraints_ReportsPrimaryKeyUniqueAndNotNull()
    {
        var response = await _service.GetSchema(
            new SchemaRequest { SessionId = _sessionId, TableName = "people", IncludeConstraints = true },
            TestServerCallContext.Create());

        var constraints = Assert.Single(response.Tables).Constraints;

        var primaryKey = Assert.Single(constraints, c => c.Type == ConstraintType.PrimaryKey);
        Assert.Equal(new[] { "id" }, primaryKey.Columns);

        var unique = Assert.Single(constraints, c => c.Type == ConstraintType.Unique);
        Assert.Equal(new[] { "email" }, unique.Columns);

        var notNull = constraints.Where(c => c.Type == ConstraintType.NotNull).Select(c => c.Columns[0]).ToArray();
        Assert.Contains("id", notNull);
        Assert.Contains("name", notNull);
        Assert.DoesNotContain("email", notNull);
    }

    [Fact]
    public async Task GetSchema_WithIndexes_ReportsTheCreatedIndex()
    {
        var response = await _service.GetSchema(
            new SchemaRequest { SessionId = _sessionId, IncludeIndexes = true },
            TestServerCallContext.Create());

        var index = Assert.Single(response.Indexes, i => i.Name == "ix_people_age");

        Assert.Equal("people", index.TableName);
        Assert.Equal(new[] { "age" }, index.Columns);
        Assert.False(index.IsUnique);
        Assert.Equal(ProtoIndexType.Hash, index.Type);
    }

    [Fact]
    public async Task GetSchema_WithInvalidSession_ThrowsUnauthenticated()
    {
        var request = new SchemaRequest { SessionId = "invalid-session-id" };

        var ex = await Assert.ThrowsAsync<RpcException>(() =>
            _service.GetSchema(request, TestServerCallContext.Create()));

        Assert.Equal(StatusCode.Unauthenticated, ex.StatusCode);
    }

    [Fact]
    public async Task GetSchema_ForAnotherDatabase_IsRejected()
    {
        // The session is bound to "testdb"; asking for "master" must not silently serve another tenant's schema.
        var request = new SchemaRequest { SessionId = _sessionId, DatabaseName = "master" };

        var ex = await Assert.ThrowsAsync<RpcException>(() =>
            _service.GetSchema(request, TestServerCallContext.Create()));

        Assert.Equal(StatusCode.PermissionDenied, ex.StatusCode);
        Assert.Contains("testdb", ex.Status.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetSchema_ReportsEachColumnOrdinal()
    {
        var response = await _service.GetSchema(
            new SchemaRequest { SessionId = _sessionId, TableName = "people" },
            TestServerCallContext.Create());

        var columns = Assert.Single(response.Tables).Columns;

        for (int i = 0; i < columns.Count; i++)
        {
            Assert.Equal(i, columns[i].Ordinal);
        }
    }

    [Fact]
    public async Task GetSchema_ForAKeylessTable_ReportsTheRowIdLocatorAndNoPrimaryKey()
    {
        await _fixture.ExecuteSetupSqlAsync("CREATE TABLE IF NOT EXISTS scratch (body TEXT)");

        var response = await _service.GetSchema(
            new SchemaRequest { SessionId = _sessionId, TableName = "scratch", IncludeConstraints = true },
            TestServerCallContext.Create());

        var table = Assert.Single(response.Tables);
        Assert.Equal("_rowid", table.RowIdColumn);
        Assert.DoesNotContain(table.Constraints, c => c.Type == ConstraintType.PrimaryKey);
        Assert.DoesNotContain(table.Columns, c => c.Name == "_rowid");
    }

    [Fact]
    public void SchemaCatalog_MapsEveryEngineIndexTypeToItsProtocolValue()
    {
        Assert.Equal(ProtoIndexType.Btree, SharpCoreDB.Server.Core.Catalog.SchemaCatalog.ToProtocolIndexType("BTREE"));
        Assert.Equal(ProtoIndexType.Hash, SharpCoreDB.Server.Core.Catalog.SchemaCatalog.ToProtocolIndexType("HASH"));
        Assert.Equal(ProtoIndexType.VectorHnsw, SharpCoreDB.Server.Core.Catalog.SchemaCatalog.ToProtocolIndexType("HNSW"));
        Assert.Equal(ProtoIndexType.Flat, SharpCoreDB.Server.Core.Catalog.SchemaCatalog.ToProtocolIndexType("FLAT"));
        Assert.Equal(ProtoIndexType.Diskann, SharpCoreDB.Server.Core.Catalog.SchemaCatalog.ToProtocolIndexType("DISKANN"));
        Assert.Equal(ProtoIndexType.Fulltext, SharpCoreDB.Server.Core.Catalog.SchemaCatalog.ToProtocolIndexType("FULLTEXT"));
        Assert.Equal(ProtoIndexType.Hash, SharpCoreDB.Server.Core.Catalog.SchemaCatalog.ToProtocolIndexType("SOMETHING"));
    }

    [Fact]
    public async Task GetSchema_WithConstraints_ReportsTheForeignKeyTargetAndItsActions()
    {
        // Issue #574: the RPC reported that a FOREIGN_KEY constraint existed but not what it referenced, so a
        // network client's generated DDL was only approximate.
        await _fixture.ExecuteSetupSqlAsync("CREATE TABLE IF NOT EXISTS customers (id INTEGER PRIMARY KEY)");
        await _fixture.ExecuteSetupSqlAsync(
            "CREATE TABLE IF NOT EXISTS orders (" +
            "id INTEGER PRIMARY KEY, " +
            "customer_id INTEGER, " +
            "quantity INTEGER CHECK (quantity > 0), " +
            "FOREIGN KEY (customer_id) REFERENCES customers(id) ON DELETE CASCADE)");

        var response = await _service.GetSchema(
            new SchemaRequest { SessionId = _sessionId, TableName = "orders", IncludeConstraints = true },
            TestServerCallContext.Create());

        var constraints = Assert.Single(response.Tables).Constraints;

        var foreignKey = Assert.Single(constraints, c => c.Type == ConstraintType.ForeignKey);
        Assert.Equal(new[] { "customer_id" }, foreignKey.Columns);
        Assert.Equal("customers", foreignKey.ReferencedTable);
        Assert.Equal(new[] { "id" }, foreignKey.ReferencedColumns);
        Assert.Equal("PRIMARY_KEY:customers", foreignKey.ReferencedConstraint);
        Assert.Equal("CASCADE", foreignKey.OnDelete);
        Assert.Equal("RESTRICT", foreignKey.OnUpdate);

        var check = Assert.Single(constraints, c => c.Type == ConstraintType.Check);
        Assert.Equal(new[] { "quantity" }, check.Columns);
        Assert.Equal("quantity > 0", check.Expression);
    }

    [Fact]
    public async Task GetSchema_WithCreateTableScript_ReturnsTheRoundTripDdl()
    {
        var withScript = await _service.GetSchema(
            new SchemaRequest { SessionId = _sessionId, TableName = "people", IncludeCreateTableScript = true },
            TestServerCallContext.Create());

        var script = Assert.Single(withScript.Tables).CreateTableScript;
        Assert.Contains("CREATE TABLE people", script, StringComparison.Ordinal);
        Assert.Contains("PRIMARY KEY", script, StringComparison.Ordinal);
        Assert.DoesNotContain("_rowid", script, StringComparison.OrdinalIgnoreCase);

        var withoutScript = await _service.GetSchema(
            new SchemaRequest { SessionId = _sessionId, TableName = "people" },
            TestServerCallContext.Create());

        Assert.Empty(Assert.Single(withoutScript.Tables).CreateTableScript);
    }

    [Fact]
    public async Task GetSchema_ReportsTheObjectType()
    {
        var response = await _service.GetSchema(
            new SchemaRequest { SessionId = _sessionId, TableName = "people" },
            TestServerCallContext.Create());

        Assert.Equal("TABLE", Assert.Single(response.Tables).Type);
    }

    [Fact]
    public async Task GetSchema_ListsAViewWithItsTypeAndColumns()
    {
        // Issue #570: the catalog listed tables only, so a studio could not show a view at all.
        await _fixture.ExecuteSetupSqlAsync("CREATE VIEW people_names AS SELECT name, email AS mail FROM people");

        var response = await _service.GetSchema(
            new SchemaRequest { SessionId = _sessionId, TableName = "people_names" },
            TestServerCallContext.Create());

        var view = Assert.Single(response.Tables);
        Assert.Equal("VIEW", view.Type);
        Assert.Equal(new[] { "name", "mail" }, view.Columns.Select(column => column.Name));
    }
}
