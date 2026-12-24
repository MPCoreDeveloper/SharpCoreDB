// <copyright file="CompositePrimaryKeyMetadataTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Schema;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// A composite <c>PRIMARY KEY (a, b)</c> is described as a PRIMARY KEY over its columns on both storage layouts and after
/// a reopen. Directory storage keeps such a key as a UNIQUE over its columns beside the hidden row id, and it was reported
/// as that UNIQUE: the declared name was lost, no PRIMARY KEY was listed and the key columns were nullable. Single-file
/// storage reported the key's index as a one-column index on the last key column.
/// </summary>
public sealed class CompositePrimaryKeyMetadataTests : IDisposable
{
    /// <summary>
    /// The table entries of a directory database's <c>meta.dat</c> exactly as the build before this change wrote them
    /// (<c>NoEncryptMode</c>), for the two tables <see cref="CreateTables"/> declares.
    /// </summary>
    private const string PreChangeMetadata =
        "{\"tables\":[{\"Name\":\"lines\",\"Columns\":[\"_rowid\",\"order_id\",\"line_no\",\"sku\"],\"ColumnTypes\":[8,0,0,1],\"PrimaryKeyIndex\":0," +
        "\"HasInternalRowId\":true,\"DataFile\":\"lines.dat\",\"StorageMode\":0,\"IsFixedWidthRecords\":false,\"FixedWidthInlineValueBytes\":24," +
        "\"IsAuto\":[true,false,false,false],\"AutoIncrementSeeds\":[1,1,1,1],\"AutoIncrementSteps\":[1,1,1,1],\"IsNotNull\":[true,false,false,false]," +
        "\"DefaultValues\":[null,null,null,null],\"DefaultExpressions\":[null,null,null,null]," +
        "\"CreateSql\":\"CREATE TABLE lines (order_id INTEGER, line_no INTEGER, sku TEXT, CONSTRAINT pk_lines PRIMARY KEY (order_id, line_no))\"," +
        "\"TableCheckConstraints\":[],\"TableCheckConstraintNames\":[],\"DeclaredConstraintNames\":{\"PRIMARY_KEY\":\"pk_lines\"}," +
        "\"ColumnCheckExpressions\":[null,null,null,null],\"GeneratedColumnExpressions\":[null,null,null,null],\"ColumnGenerationKinds\":null," +
        "\"ColumnLocaleNames\":[null,null,null,null],\"Indexes\":null,\"UniqueConstraints\":[[\"order_id\",\"line_no\"]],\"ForeignKeys\":[]," +
        "\"ColumnCollations\":[0,0,0,0],\"AutoIncrementCounters\":{}}," +
        "{\"Name\":\"cells\",\"Columns\":[\"_rowid\",\"x\",\"y\",\"v\"],\"ColumnTypes\":[8,0,0,1],\"PrimaryKeyIndex\":0,\"HasInternalRowId\":true," +
        "\"DataFile\":\"cells.dat\",\"StorageMode\":0,\"IsFixedWidthRecords\":false,\"FixedWidthInlineValueBytes\":24," +
        "\"IsAuto\":[true,false,false,false],\"AutoIncrementSeeds\":[1,1,1,1],\"AutoIncrementSteps\":[1,1,1,1],\"IsNotNull\":[true,false,false,false]," +
        "\"DefaultValues\":[null,null,null,null],\"DefaultExpressions\":[null,null,null,null]," +
        "\"CreateSql\":\"CREATE TABLE cells (x INTEGER, y INTEGER, v TEXT, PRIMARY KEY (x, y))\",\"TableCheckConstraints\":[]," +
        "\"TableCheckConstraintNames\":[],\"DeclaredConstraintNames\":null,\"ColumnCheckExpressions\":[null,null,null,null]," +
        "\"GeneratedColumnExpressions\":[null,null,null,null],\"ColumnGenerationKinds\":null,\"ColumnLocaleNames\":[null,null,null,null]," +
        "\"Indexes\":null,\"UniqueConstraints\":[[\"x\",\"y\"]],\"ForeignKeys\":[],\"ColumnCollations\":[0,0,0,0],\"AutoIncrementCounters\":{}}]," +
        "\"ulidSpec\":true}";

    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_CompositePk_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    public CompositePrimaryKeyMetadataTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public static TheoryData<string> Modes => new() { "directory", "single-file" };

    public void Dispose()
    {
        foreach (var db in _opened)
        {
            try
            {
                (db as IDisposable)?.Dispose();
            }
            catch (Exception)
            {
                // A database that is already closed is not a test failure.
            }
        }

        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of a temp directory.
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void GetConstraints_CompositePrimaryKey_IsThePrimaryKeyUnderItsNameThroughReopen(string mode)
    {
        var path = PathFor(mode, "constraints");
        var db = OpenAt(mode, path);
        CreateTables(db);

        AssertCompositeKeys(db);
        Close(db);

        AssertCompositeKeys(OpenAt(mode, path));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void GetColumns_CompositePrimaryKeyColumns_AreNotNullableThroughReopen(string mode)
    {
        var path = PathFor(mode, "columns");
        var db = OpenAt(mode, path);
        CreateTables(db);

        AssertKeyColumnsNotNull(db);
        Close(db);

        AssertKeyColumnsNotNull(OpenAt(mode, path));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void InformationSchema_CompositePrimaryKey_ListsThePrimaryKeyItsColumnsAndNotNull(string mode)
    {
        var path = PathFor(mode, "info_schema");
        var db = OpenAt(mode, path);
        CreateTables(db);

        AssertInformationSchema(db);
        Close(db);

        AssertInformationSchema(OpenAt(mode, path));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void GetIndexes_CompositePrimaryKey_IsOnePrimaryKeyIndexOverEveryKeyColumn(string mode)
    {
        var path = PathFor(mode, "indexes");
        var db = OpenAt(mode, path);
        CreateTables(db);

        AssertKeyIndex(db);
        Close(db);

        AssertKeyIndex(OpenAt(mode, path));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void AlterTableAddPrimaryKey_Composite_IsReportedAsThePrimaryKeyThroughReopen(string mode)
    {
        var path = PathFor(mode, "alter");
        var db = OpenAt(mode, path);
        db.ExecuteSQL("CREATE TABLE grid (x INTEGER, y INTEGER, v TEXT)");
        db.ExecuteSQL("ALTER TABLE grid ADD CONSTRAINT pk_grid PRIMARY KEY (x, y)");

        AssertPrimaryKey(db, "grid", "pk_grid", ["x", "y"]);
        Close(db);

        var reopened = OpenAt(mode, path);
        AssertPrimaryKey(reopened, "grid", "pk_grid", ["x", "y"]);
        reopened.ExecuteSQL("ALTER TABLE grid DROP CONSTRAINT pk_grid");
        Assert.DoesNotContain(((IMetadataProvider)reopened).GetConstraints("grid"), c => c.Kind == ConstraintKind.PrimaryKey);
    }

    [Fact]
    public void Open_DirectoryDatabaseWrittenBeforeTheChange_ReportsItsCompositeKeysAndKeepsWorking()
    {
        var path = Path.Combine(_root, "pre_change");
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "meta.dat"), PreChangeMetadata);
        File.WriteAllBytes(Path.Combine(path, "lines.dat"), []);
        File.WriteAllBytes(Path.Combine(path, "cells.dat"), []);

        var db = OpenPreChange(path);
        AssertCompositeKeys(db);
        AssertKeyColumnsNotNull(db);
        db.ExecuteSQL("INSERT INTO lines (order_id, line_no, sku) VALUES (1, 1, 'a')");
        db.ExecuteSQL("INSERT INTO lines (order_id, line_no, sku) VALUES (1, 2, 'b')");
        Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("INSERT INTO lines (order_id, line_no, sku) VALUES (1, 2, 'dup')"));
        Close(db);

        var reopened = OpenPreChange(path);
        AssertCompositeKeys(reopened);
        Assert.Equal(2, reopened.ExecuteQuery("SELECT sku FROM lines").Count);
        Assert.ThrowsAny<Exception>(() => reopened.ExecuteSQL("INSERT INTO lines (order_id, line_no, sku) VALUES (1, 1, 'dup')"));
    }

    private static void CreateTables(IDatabase db)
    {
        db.ExecuteSQL("CREATE TABLE lines (order_id INTEGER, line_no INTEGER, sku TEXT, CONSTRAINT pk_lines PRIMARY KEY (order_id, line_no))");
        db.ExecuteSQL("CREATE TABLE cells (x INTEGER, y INTEGER, v TEXT, PRIMARY KEY (x, y))");
    }

    private static void AssertCompositeKeys(IDatabase db)
    {
        AssertPrimaryKey(db, "lines", "pk_lines", ["order_id", "line_no"]);
        AssertPrimaryKey(db, "cells", "PRIMARY_KEY:cells", ["x", "y"]);
    }

    private static void AssertPrimaryKey(IDatabase db, string table, string name, string[] columns)
    {
        var meta = (IMetadataProvider)db;
        var constraints = meta.GetConstraints(table);
        var primaryKey = Assert.Single(constraints, c => c.Kind == ConstraintKind.PrimaryKey);
        Assert.Equal(name, primaryKey.Name);
        Assert.Equal(columns, primaryKey.Columns);
        Assert.DoesNotContain(constraints, c => c.Kind == ConstraintKind.Unique);
        Assert.Equal(columns, db.GetTables().Single(t => t.Name == table).PrimaryKeyColumns);
    }

    private static void AssertKeyColumnsNotNull(IDatabase db)
    {
        var columns = ((IMetadataProvider)db).GetColumns("lines");
        Assert.All(columns.Where(c => c.Name is "order_id" or "line_no"), c =>
        {
            Assert.False(c.IsNullable);
            Assert.True(c.IsPrimaryKey);
        });
        var sku = Assert.Single(columns, c => c.Name == "sku");
        Assert.True(sku.IsNullable);
        Assert.False(sku.IsPrimaryKey);
    }

    private static void AssertInformationSchema(IDatabase db)
    {
        var constraints = db.ExecuteQuery(
            "SELECT constraint_name, constraint_type FROM information_schema.table_constraints WHERE table_name = 'lines'");
        Assert.Equal(["pk_lines|PRIMARY KEY"], constraints.Select(r => $"{r["constraint_name"]}|{r["constraint_type"]}"));

        var keys = db.ExecuteQuery(
            "SELECT constraint_name, column_name, ordinal_position FROM information_schema.key_column_usage WHERE table_name = 'lines' " +
            "ORDER BY ordinal_position");
        Assert.Equal(
            ["pk_lines|order_id|1", "pk_lines|line_no|2"],
            keys.Select(r => $"{r["constraint_name"]}|{r["column_name"]}|{r["ordinal_position"]}"));

        var nullable = db.ExecuteQuery(
            "SELECT column_name, is_nullable FROM information_schema.columns WHERE table_name = 'lines' ORDER BY ordinal_position");
        Assert.Equal(
            ["order_id|NO", "line_no|NO", "sku|YES"],
            nullable.Select(r => $"{r["column_name"]}|{r["is_nullable"]}"));
    }

    private static void AssertKeyIndex(IDatabase db)
    {
        var key = ((IMetadataProvider)db).GetIndexes("lines").Where(i => i.IsPrimaryKey).ToList();
        Assert.Equal(["order_id", "line_no"], key.Select(i => i.Column));
        Assert.Single(key.Select(i => i.Name).Distinct());
        Assert.All(key, i => Assert.True(i.IsUnique));
        Assert.DoesNotContain(((IMetadataProvider)db).GetIndexes("lines"), i => i.Column == "_rowid");
    }

    private IDatabase OpenPreChange(string path)
    {
        var db = _factory.Create(path, "pw", false, new DatabaseConfig { NoEncryptMode = true });
        _opened.Add(db);
        return db;
    }

    private string PathFor(string mode, string name) =>
        Path.Combine(_root, mode == "single-file" ? $"{name}.scdb" : name);

    private IDatabase OpenAt(string mode, string path)
    {
        var db = mode == "single-file"
            ? _factory.CreateWithOptions(path, "pw", DatabaseOptions.CreateSingleFileDefault())
            : _factory.Create(path, "pw");

        _opened.Add(db);
        return db;
    }

    private void Close(IDatabase db)
    {
        db.Flush();
        (db as IDisposable)?.Dispose();
        _opened.Remove(db);
    }
}
