// <copyright file="DialectProfileTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Services;
using System;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// Phase 2 dialect-profile foundation (spec 010): Native/Sqlite profiles, SQLite integer affinity, explicit
/// refusal of the not-yet-implemented PostgreSQL/T-SQL profiles, and connection-string dialect selection.
/// </summary>
public sealed class DialectProfileTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly ServiceProvider _provider;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_Dialect_{Guid.NewGuid():N}");

    public DialectProfileTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _provider = services.BuildServiceProvider();
        _factory = _provider.GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
        _provider.Dispose();
    }

    private string PathFor(bool singleFile) => Path.Combine(_root, singleFile ? "db.scdb" : "dir");

    [Fact]
    public void Defaults_AreNative_WithUnchangedAffinity()
    {
        var config = new DatabaseConfig();
        Assert.Equal(SqlDialectKind.Native, config.SqlDialect);
        Assert.False(config.UseSqliteIntegerAffinity);

        var native = DialectProfile.For(SqlDialectKind.Native);
        Assert.True(native.IsImplemented);
        Assert.True(native.SupportsSqliteRowIdNames);
        Assert.False(native.ImpliesSqliteIntegerAffinity);

        var sqlite = DialectProfile.For(SqlDialectKind.Sqlite);
        Assert.True(sqlite.IsImplemented);
        Assert.True(sqlite.ImpliesSqliteIntegerAffinity);
        Assert.True(sqlite.SupportsSqliteRowIdNames);
        Assert.True(new DatabaseConfig { SqlDialect = SqlDialectKind.Sqlite }.UseSqliteIntegerAffinity);
        Assert.True(new DatabaseConfig { UseSqliteIntegerAffinity = true }.UseSqliteIntegerAffinity);

        var postgres = DialectProfile.For(SqlDialectKind.Postgres);
        Assert.True(postgres.IsImplemented);
        Assert.False(postgres.SupportsSqliteRowIdNames);
        Assert.False(postgres.ImpliesSqliteIntegerAffinity);
        Assert.True(DialectProfile.For(SqlDialectKind.TSql).IsImplemented);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SqliteProfile_MapsIntegerToInt64_OnBothStorages(bool singleFile)
    {
        var db = _factory.Create(PathFor(singleFile), "pw", config: new DatabaseConfig
        {
            SqlDialect = SqlDialectKind.Sqlite,
        });
        try
        {
            db.ExecuteSQL("CREATE TABLE t(id INTEGER, b TEXT)");
            Assert.True(db.TryGetTable("t", out var table));
            Assert.Equal(DataType.Long, table.ColumnTypes[table.Columns.IndexOf("id")]);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeProfile_KeepsIntegerInt32ByDefault(bool singleFile)
    {
        var db = _factory.Create(PathFor(singleFile), "pw");
        try
        {
            db.ExecuteSQL("CREATE TABLE t(id INTEGER, b TEXT)");
            Assert.True(db.TryGetTable("t", out var table));
            Assert.Equal(DataType.Integer, table.ColumnTypes[table.Columns.IndexOf("id")]);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TsqlProfile_OpensOnBothStorages(bool singleFile)
    {
        var db = _factory.Create(PathFor(singleFile), "pw", config: new DatabaseConfig { SqlDialect = SqlDialectKind.TSql });
        try
        {
            db.ExecuteSQL("CREATE TABLE [t] ([id] INTEGER, [name] TEXT)");
            db.ExecuteSQL("INSERT INTO [t] ([id], [name]) VALUES (1, 'a')");
            Assert.Equal(["1|a"], db.ExecuteQuery("SELECT [id], [name] FROM [t]")
                .Select(static r => $"{r["id"]}|{r["name"]}"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SqliteProfile_WithVirtualRowIdMode_Works(bool singleFile)
    {
        var db = _factory.Create(PathFor(singleFile), "pw", config: new DatabaseConfig
        {
            SqlDialect = SqlDialectKind.Sqlite,
            SqliteRowIdMode = SqliteRowIdMode.VirtualInteger,
        });
        try
        {
            db.ExecuteSQL("CREATE TABLE t(a INTEGER, b TEXT)");
            db.ExecuteSQL("INSERT INTO t (a, b) VALUES (10, 'p')");
            db.ExecuteSQL("INSERT INTO t (a, b) VALUES (20, 'q')");
            Assert.Equal(["1|10", "2|20"], [.. db.ExecuteQuery("SELECT rowid, a FROM t ORDER BY rowid")
                .Select(r => $"{r["rowid"]}|{r["a"]}")]);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void ConnectionStringBuilder_ParsesAndRoundTripsDialect()
    {
        var builder = new ConnectionStringBuilder("Data Source=test.scdb;Password=pw;Dialect=postgresql");
        Assert.Equal(SqlDialectKind.Postgres, builder.Dialect);
        Assert.Contains("Dialect=Postgres", builder.BuildConnectionString());

        Assert.Equal(SqlDialectKind.Sqlite, new ConnectionStringBuilder("Dialect=Sqlite").Dialect);
        Assert.Equal(SqlDialectKind.TSql, new ConnectionStringBuilder("Sql Dialect=sqlserver").Dialect);
        Assert.Equal(SqlDialectKind.Native, new ConnectionStringBuilder("Data Source=test.scdb").Dialect);
        Assert.Throws<ArgumentException>(() => new ConnectionStringBuilder("Dialect=oracle"));

        var rowIdBuilder = new ConnectionStringBuilder("Data Source=test.scdb;SqliteRowIdMode=virtual");
        Assert.Equal(SqliteRowIdMode.VirtualInteger, rowIdBuilder.SqliteRowIdMode);
        Assert.Contains("SqliteRowIdMode=VirtualInteger", rowIdBuilder.BuildConnectionString());
        Assert.Equal(SqliteRowIdMode.NativeUlid, new ConnectionStringBuilder("Data Source=test.scdb").SqliteRowIdMode);
        Assert.Throws<ArgumentException>(() => new ConnectionStringBuilder("SqliteRowIdMode=random"));
    }

    [Fact]
    public void DatabasePool_UsesTheDialectFromTheConnectionString()
    {
        var pool = new DatabasePool(_provider);
        using (pool)
        {
            var db = pool.GetDatabase($"Data Source={PathFor(false)};Password=pw;Dialect=sqlite;SqliteRowIdMode=virtual");
            db.ExecuteSQL("CREATE TABLE t(id INTEGER)");
            Assert.True(db.TryGetTable("t", out var table));
            Assert.Equal(DataType.Long, table.ColumnTypes[table.Columns.IndexOf("id")]);
            Assert.Contains("__scdb_vrowid", table.Columns);

            var tsql = pool.GetDatabase($"Data Source={PathFor(true)};Password=pw;Dialect=tsql");
            tsql.ExecuteSQL("CREATE TABLE [tsql_probe] ([id] INTEGER)");
            Assert.True(tsql.TryGetTable("tsql_probe", out _));
        }
    }

    [Fact]
    public void SqlDialectFactory_MapsProfileKinds()
    {
        Assert.IsType<SharpCoreDbDialect>(SqlDialectFactory.Create(SqlDialectKind.Native));
        Assert.IsType<SqliteDialect>(SqlDialectFactory.Create(SqlDialectKind.Sqlite));
        Assert.IsType<PostgreSqlDialect>(SqlDialectFactory.Create(SqlDialectKind.Postgres));
        Assert.IsType<SqlServerDialect>(SqlDialectFactory.Create(SqlDialectKind.TSql));
    }
}
