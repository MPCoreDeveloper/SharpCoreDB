// <copyright file="TsqlPhase4CompletionTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using SharpCoreDB.Interfaces;
using SharpCoreDB.Services;
using System;
using System.Linq;
using Xunit;

/// <summary>Phase 4 completion: real IDENTITY(seed, step), deeper sys.* catalogs and per-session dialect override.</summary>
public sealed class TsqlPhase4CompletionTests : IDisposable
{
    private readonly DialectProfileTestHost _host = new("SCDB_TSqlPhase4", "tsqlp4");

    public void Dispose() => _host.Dispose();

    private IDatabase Open(bool singleFile, SqlDialectKind dialect = SqlDialectKind.TSql) =>
        _host.Open(dialect, singleFile);

    private static string Text(object? value) => DialectProfileTestHost.Text(value);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TsqlIdentitySeedAndStep_SurviveReopen(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE [ids] ([id] INTEGER IDENTITY(10,5) PRIMARY KEY, [name] TEXT)");
            db.ExecuteSQL("INSERT INTO [ids] ([name]) VALUES ('a'), ('b')");
            Assert.Equal(["10", "15"], db.ExecuteQuery("SELECT [id] FROM [ids] ORDER BY [id]")
                .Select(static r => Text(r["id"])));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        db = Open(singleFile);
        try
        {
            db.ExecuteSQL("INSERT INTO [ids] ([name]) VALUES ('c')");
            Assert.Equal(["10", "15", "20"], db.ExecuteQuery("SELECT [id] FROM [ids] ORDER BY [id]")
                .Select(static r => Text(r["id"])));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TsqlSysCatalogViewsIndexesAndObjectFunctions_Work(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE [t] ([id] INTEGER IDENTITY(5,2) PRIMARY KEY, [name] TEXT)");
            db.ExecuteSQL("CREATE VIEW [v] AS SELECT [id] FROM [t]");
            db.ExecuteSQL("CREATE INDEX idx_t_name ON [t] ([name])");

            Assert.Equal(["v"], db.ExecuteQuery("SELECT name FROM sys.views ORDER BY name")
                .Select(static r => Text(r["name"])));
            Assert.Equal(["t", "v"], db.ExecuteQuery("SELECT name FROM sys.objects ORDER BY name")
                .Select(static r => Text(r["name"])));
            Assert.Equal(["id:1", "name:0"], db.ExecuteQuery(
                "SELECT name, is_identity FROM sys.columns WHERE table_name = 't' ORDER BY column_id")
                .Select(static r => $"{r["name"]}:{r["is_identity"]}"));
            // Issue #937: the primary key's index is a row of sys.indexes (index_id 1, CLUSTERED) beside the
            // declared index (index_id 2), so the key is reported first.
            Assert.Equal(["id", "idx_t_name"], db.ExecuteQuery(
                    "SELECT name FROM sys.indexes WHERE table_name = 't' ORDER BY index_id")
                .Select(static r => Text(r["name"])));

            var tableId = Text(db.ExecuteQuery("SELECT object_id FROM sys.tables WHERE name = 't'").Single()["object_id"]);
            var row = db.ExecuteQuery(
                "SELECT OBJECT_ID('t') AS oid, DB_NAME() AS db, SCHEMA_NAME() AS sch, TYPE_NAME(56) AS typ").Single();
            Assert.Equal(tableId, Text(row["oid"]));
            Assert.False(string.IsNullOrWhiteSpace(Text(row["db"])));
            Assert.Equal("dbo", Text(row["sch"]));
            Assert.Equal("int", Text(row["typ"]));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DialectContext_OverridesSharedDatabasePerSessionWithoutCrossTalk(bool singleFile)
    {
        var db = Open(singleFile, SqlDialectKind.Native);
        try
        {
            db.ExecuteSQL("CREATE TABLE base (id INTEGER, name TEXT)");

            using (DialectContext.Push(SqlDialectKind.TSql, "session-a"))
            {
                db.ExecuteSQL("DECLARE @x INT = 1");
                db.ExecuteSQL("INSERT INTO [base] ([id], [name]) VALUES (1, 'a'), (2, 'b')");
                Assert.Equal("1", Text(db.ExecuteQuery("SELECT @x AS x").Single()["x"]));
                Assert.Equal(["1"], db.ExecuteQuery("SELECT TOP 1 [id] FROM [base] ORDER BY [id]")
                    .Select(static r => Text(r["id"])));
            }

            Assert.ThrowsAny<Exception>(() => db.ExecuteQuery("SELECT GETDATE() AS g"));

            using (DialectContext.Push(SqlDialectKind.TSql, "session-b"))
            {
                db.ExecuteSQL("DECLARE @x INT = 2");
                Assert.Equal("2", Text(db.ExecuteQuery("SELECT @x AS x").Single()["x"]));
            }

            using (DialectContext.Push(SqlDialectKind.TSql, "session-a"))
            {
                Assert.Equal("1", Text(db.ExecuteQuery("SELECT @x AS x").Single()["x"]));
            }
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }
}
