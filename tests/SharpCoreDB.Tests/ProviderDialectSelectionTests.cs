// <copyright file="ProviderDialectSelectionTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using SharpCoreDB.Data.Provider;
using System;
using System.IO;
using Xunit;

/// <summary>
/// ADO.NET provider selection of the SQL dialect profile and SQLite rowid compatibility mode through the
/// connection string (spec 010 Phase 5 / Phase 2 wiring).
/// </summary>
public sealed class ProviderDialectSelectionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_ProviderDialect_{Guid.NewGuid():N}");

    public ProviderDialectSelectionTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public void ConnectionStringBuilder_ParsesDialectAndRowIdMode()
    {
        var builder = new SharpCoreDBConnectionStringBuilder
        {
            ConnectionString = "Path=test.scdb;Password=pw;Dialect=postgresql;SqliteRowIdMode=virtual",
        };
        Assert.Equal(SqlDialectKind.Postgres, builder.Dialect);
        Assert.Equal(SqliteRowIdMode.VirtualInteger, builder.SqliteRowIdMode);

        Assert.Equal(SqlDialectKind.Sqlite, new SharpCoreDBConnectionStringBuilder { ConnectionString = "Sql Dialect=sqlite" }.Dialect);
        Assert.Equal(SqlDialectKind.TSql, new SharpCoreDBConnectionStringBuilder { ConnectionString = "Dialect=sqlserver" }.Dialect);
        Assert.Equal(SqlDialectKind.Native, new SharpCoreDBConnectionStringBuilder { ConnectionString = "Path=test.scdb" }.Dialect);
        Assert.Equal(SqliteRowIdMode.NativeUlid, new SharpCoreDBConnectionStringBuilder { ConnectionString = "RowIdMode=native" }.SqliteRowIdMode);

        builder.Dialect = SqlDialectKind.Sqlite;
        builder.SqliteRowIdMode = SqliteRowIdMode.VirtualInteger;
        Assert.Contains("dialect=sqlite", builder.ConnectionString, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("sqliterowidmode=virtualinteger", builder.ConnectionString, StringComparison.OrdinalIgnoreCase);

        Assert.Throws<ArgumentException>(() =>
            new SharpCoreDBConnectionStringBuilder { ConnectionString = "Dialect=oracle" }.Dialect);
        Assert.Throws<ArgumentException>(() =>
            new SharpCoreDBConnectionStringBuilder { ConnectionString = "SqliteRowIdMode=random" }.SqliteRowIdMode);
    }

    [Fact]
    public void Open_AppliesSqliteProfileAndVirtualRowIdMode()
    {
        var path = Path.Combine(_root, "sqlite-profile");
        using var connection = new SharpCoreDBConnection(
            $"Path={path};Password=pw;Dialect=Sqlite;SqliteRowIdMode=VirtualInteger");
        connection.Open();

        var db = connection.DbInstance!;
        db.ExecuteSQL("CREATE TABLE t (id INTEGER, b TEXT)");
        Assert.True(db.TryGetTable("t", out var table));
        Assert.Equal(DataType.Long, table.ColumnTypes[table.Columns.IndexOf("id")]);
        Assert.Contains("__scdb_vrowid", table.Columns);

        db.ExecuteSQL("INSERT INTO t (id, b) VALUES (7, 'x')");
        var rows = db.ExecuteQuery("SELECT rowid, id FROM t");
        Assert.Single(rows);
        Assert.Equal("7", Convert.ToString(rows[0]["id"], System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Open_TsqlDialect_AppliesProfile()
    {
        var path = Path.Combine(_root, "tsql-profile");
        using var connection = new SharpCoreDBConnection($"Path={path};Password=pw;Dialect=TSql");
        connection.Open();
        var db = connection.DbInstance!;
        db.ExecuteSQL("CREATE TABLE [tsql_items] ([id] INTEGER IDENTITY(1,1) PRIMARY KEY, [name] TEXT)");
        db.ExecuteSQL("INSERT INTO [tsql_items] ([name]) VALUES ('a')");
        var rows = db.ExecuteQuery("SELECT TOP 1 [id], [name] FROM [tsql_items]");
        Assert.Single(rows);
        Assert.Equal("1", Convert.ToString(rows[0]["id"], System.Globalization.CultureInfo.InvariantCulture));
    }
}
