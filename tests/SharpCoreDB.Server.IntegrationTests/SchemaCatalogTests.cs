// <copyright file="SchemaCatalogTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Server.Core.Catalog;
using Proto = SharpCoreDB.Server.Protocol;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Unit tests for <see cref="SchemaCatalog"/> — the new default/identity metadata surfaced for issue #559 and the
/// type/constraint/index mappings the schema RPC depends on.
/// </summary>
public sealed class SchemaCatalogTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();
    private IDatabase _db = null!;

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _db = _fixture.DatabaseRegistry!.GetDatabase("testdb")!.Database;
        await _fixture.ExecuteSetupSqlAsync(
            "CREATE TABLE IF NOT EXISTS sc_probe (id INTEGER PRIMARY KEY, code TEXT UNIQUE, amount REAL, note TEXT DEFAULT 'x')");
    }

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public void ToParameterValue_MapsClrValues()
    {
        Assert.Equal(5, SchemaCatalog.ToParameterValue(5).IntValue);
        Assert.Equal(6L, SchemaCatalog.ToParameterValue(6L).LongValue);
        Assert.Equal(1.5, SchemaCatalog.ToParameterValue(1.5).DoubleValue);
        Assert.Equal(2.5, SchemaCatalog.ToParameterValue(2.5m).DoubleValue);
        Assert.True(SchemaCatalog.ToParameterValue(true).BoolValue);
        Assert.Equal("x", SchemaCatalog.ToParameterValue("x").StringValue);
        Assert.NotNull(SchemaCatalog.ToParameterValue(DateTime.UtcNow).TimestampValue);

        var guid = Guid.NewGuid();
        Assert.Equal(guid.ToString(), SchemaCatalog.ToParameterValue(guid).GuidValue);

        Assert.Equal(Proto.ParameterValue.ValueOneofCase.None, SchemaCatalog.ToParameterValue(null).ValueCase);
        Assert.False(string.IsNullOrEmpty(SchemaCatalog.ToParameterValue(new object()).StringValue));
    }

    [Fact]
    public void ToProtocolType_MapsEveryEngineType()
    {
        Assert.Equal(Proto.DataType.Integer, SchemaCatalog.ToProtocolType(SharpCoreDB.DataType.Integer));
        Assert.Equal(Proto.DataType.Long, SchemaCatalog.ToProtocolType(SharpCoreDB.DataType.Long));
        Assert.Equal(Proto.DataType.Real, SchemaCatalog.ToProtocolType(SharpCoreDB.DataType.Real));
        Assert.Equal(Proto.DataType.Decimal, SchemaCatalog.ToProtocolType(SharpCoreDB.DataType.Decimal));
        Assert.Equal(Proto.DataType.Blob, SchemaCatalog.ToProtocolType(SharpCoreDB.DataType.Blob));
        Assert.Equal(Proto.DataType.Boolean, SchemaCatalog.ToProtocolType(SharpCoreDB.DataType.Boolean));
        Assert.Equal(Proto.DataType.Datetime, SchemaCatalog.ToProtocolType(SharpCoreDB.DataType.DateTime));
        Assert.Equal(Proto.DataType.Guid, SchemaCatalog.ToProtocolType(SharpCoreDB.DataType.Guid));
        Assert.Equal(Proto.DataType.Ulid, SchemaCatalog.ToProtocolType(SharpCoreDB.DataType.Ulid));
        Assert.Equal(Proto.DataType.Rowref, SchemaCatalog.ToProtocolType(SharpCoreDB.DataType.RowRef));
        Assert.Equal(Proto.DataType.Vector, SchemaCatalog.ToProtocolType(SharpCoreDB.DataType.Vector));
        Assert.Equal(Proto.DataType.String, SchemaCatalog.ToProtocolType(SharpCoreDB.DataType.String));
    }

    [Fact]
    public void ToProtocolConstraintType_MapsEveryKind()
    {
        Assert.Equal(Proto.ConstraintType.PrimaryKey, SchemaCatalog.ToProtocolConstraintType(ConstraintKind.PrimaryKey));
        Assert.Equal(Proto.ConstraintType.Unique, SchemaCatalog.ToProtocolConstraintType(ConstraintKind.Unique));
        Assert.Equal(Proto.ConstraintType.ForeignKey, SchemaCatalog.ToProtocolConstraintType(ConstraintKind.ForeignKey));
        Assert.Equal(Proto.ConstraintType.Check, SchemaCatalog.ToProtocolConstraintType(ConstraintKind.Check));
        Assert.Equal(Proto.ConstraintType.NotNull, SchemaCatalog.ToProtocolConstraintType((ConstraintKind)999));
    }

    [Fact]
    public void ToProtocolIndexType_MapsEveryType()
    {
        Assert.Equal(Proto.IndexType.Btree, SchemaCatalog.ToProtocolIndexType("BTREE"));
        Assert.Equal(Proto.IndexType.Fulltext, SchemaCatalog.ToProtocolIndexType("fulltext"));
        Assert.Equal(Proto.IndexType.VectorHnsw, SchemaCatalog.ToProtocolIndexType("HNSW"));
        Assert.Equal(Proto.IndexType.Flat, SchemaCatalog.ToProtocolIndexType("FLAT"));
        Assert.Equal(Proto.IndexType.Diskann, SchemaCatalog.ToProtocolIndexType("DISKANN"));
        Assert.Equal(Proto.IndexType.Hash, SchemaCatalog.ToProtocolIndexType("unknown"));
    }

    [Fact]
    public void ReadTables_ProjectsColumnsWithOrdinals()
    {
        var tables = SchemaCatalog.ReadTables(_db, "sc_probe", includeIndexes: true, includeConstraints: true);
        var table = Assert.Single(tables);

        Assert.Equal("sc_probe", table.Name);
        Assert.Equal(4, table.Columns.Count);
        Assert.Equal("id", table.Columns[0].Name);
        Assert.True(table.Columns[0].IsPrimaryKey);
    }

    [Fact]
    public void BuildSchemaResponse_CarriesColumnsConstraintsAndOrdinals()
    {
        var response = SchemaCatalog.BuildSchemaResponse(_db, "sc_probe", includeIndexes: true, includeConstraints: true);
        var table = Assert.Single(response.Tables);

        Assert.Equal("sc_probe", table.Name);
        Assert.Equal(4, table.Columns.Count);
        for (var i = 0; i < table.Columns.Count; i++)
        {
            Assert.Equal(i, table.Columns[i].Ordinal);
        }

        Assert.Contains(table.Constraints, constraint =>
            constraint.Type == Proto.ConstraintType.PrimaryKey &&
            constraint.Columns.Contains("id"));
    }

    [Fact]
    public async Task BuildSchemaResponse_CarriesSchemasAndEachTablesSchema()
    {
        // Issue #874: the response had no schema list and a table only its flat name.
        await _fixture.ExecuteSetupSqlAsync("CREATE TABLE IF NOT EXISTS sc_region.sc_qualified (id INTEGER PRIMARY KEY)");

        var response = SchemaCatalog.BuildSchemaResponse(_db, tableName: null, includeIndexes: false, includeConstraints: false);

        Assert.Equal(["public", "information_schema", "pg_catalog"], response.Schemas.Take(3));
        Assert.Contains("sc_region", response.Schemas);

        var qualified = Assert.Single(response.Tables, static t => t.Name == "sc_region.sc_qualified");
        Assert.Equal("sc_region", qualified.SchemaName);
        Assert.Equal("public", Assert.Single(response.Tables, static t => t.Name == "sc_probe").SchemaName);
    }
}
