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
            Assert.Equal(["t_pkey", "idx_t_name"], db.ExecuteQuery(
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

    [Fact]
    public void DialectContext_ScopesValidateAndRestore()
    {
        Assert.Null(DialectContext.Current);
        Assert.Null(DialectContext.CurrentSessionKey);
        Assert.Equal(SqlDialectKind.Native, DialectContext.Effective(SqlDialectKind.Native));

        using (DialectContext.Push(SqlDialectKind.Postgres, "session-1"))
        {
            Assert.Equal(SqlDialectKind.Postgres, DialectContext.Current);
            Assert.Equal(SqlDialectKind.Postgres, DialectContext.Effective(SqlDialectKind.Native));
            Assert.Equal("session-1", DialectContext.CurrentSessionKey);

            using (DialectContext.Push(SqlDialectKind.TSql))
            {
                Assert.Equal(SqlDialectKind.TSql, DialectContext.Current);
                Assert.Equal(SqlDialectKind.TSql, DialectContext.Effective(SqlDialectKind.Postgres));
                Assert.Equal("session-1", DialectContext.CurrentSessionKey);
            }

            Assert.Equal(SqlDialectKind.Postgres, DialectContext.Current);
            Assert.Equal("session-1", DialectContext.CurrentSessionKey);
        }

        Assert.Null(DialectContext.Current);
        Assert.Null(DialectContext.CurrentSessionKey);
        Assert.ThrowsAny<ArgumentException>(() => DialectContext.Push((SqlDialectKind)999));
    }

    [Fact]
    public void SqlIdentityClause_ReadsAnsiAndTsqlAndValidatesStep()
    {
        // The identity clause of a definition: ReadGeneration answers how the column generates its values (null when
        // there is no clause), TryRead the declared seed and step. Issue #936's epic renamed the old IsIdentity helper
        // into ReadGeneration, so the assertions follow the returned generation instead of a bool.
        Assert.Null(SqlIdentityClause.ReadGeneration("", allowTsqlIdentity: true));
        Assert.Null(SqlIdentityClause.ReadGeneration("id INTEGER", allowTsqlIdentity: true));
        Assert.False(SqlIdentityClause.TryRead("id INTEGER", allowTsqlIdentity: true, out _, out _));

        Assert.Equal(
            SqlIdentityClause.ByDefault,
            SqlIdentityClause.ReadGeneration("id INTEGER IDENTITY(10, 5)", allowTsqlIdentity: true));
        Assert.True(SqlIdentityClause.TryRead("id INTEGER IDENTITY(-2, 5)", out long seed, out long step));
        Assert.Equal(-2, seed);
        Assert.Equal(5, step);
        Assert.True(SqlIdentityClause.TryRead("id INTEGER IDENTITY(10, 5)", allowTsqlIdentity: true, out seed, out step));
        Assert.Equal(10, seed);
        Assert.Equal(5, step);

        Assert.Null(SqlIdentityClause.ReadGeneration("id INTEGER IDENTITY(10, 5)", allowTsqlIdentity: false));
        Assert.False(SqlIdentityClause.TryRead("id INTEGER IDENTITY(10, 5)", allowTsqlIdentity: false, out _, out _));
        Assert.Equal(
            SqlIdentityClause.Always,
            SqlIdentityClause.ReadGeneration("id INTEGER GENERATED ALWAYS AS IDENTITY", allowTsqlIdentity: false));
        Assert.True(SqlIdentityClause.TryRead(
            "id INTEGER GENERATED ALWAYS AS IDENTITY",
            allowTsqlIdentity: false,
            out seed,
            out step));
        Assert.Equal(1, seed);
        Assert.Equal(1, step);
        Assert.Equal(
            SqlIdentityClause.ByDefault,
            SqlIdentityClause.ReadGeneration("id INTEGER GENERATED BY DEFAULT AS IDENTITY", allowTsqlIdentity: false));
        Assert.Throws<InvalidOperationException>(() =>
            SqlIdentityClause.TryRead("id INTEGER IDENTITY(1, 0)", allowTsqlIdentity: true, out _, out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TsqlIdentity_SeedZeroAndDescendingStep_SurviveReopen(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE [z] ([id] INTEGER IDENTITY(0,5) PRIMARY KEY, [name] TEXT)");
            db.ExecuteSQL("CREATE TABLE [d] ([id] INTEGER IDENTITY(10,-2) PRIMARY KEY, [name] TEXT)");
            db.ExecuteSQL("INSERT INTO [z] ([name]) VALUES ('a'), ('b')");
            db.ExecuteSQL("INSERT INTO [d] ([name]) VALUES ('a'), ('b')");
            Assert.Equal(["0", "5"], db.ExecuteQuery("SELECT [id] FROM [z] ORDER BY [name]")
                .Select(static r => Text(r["id"])));
            Assert.Equal(["10", "8"], db.ExecuteQuery("SELECT [id] FROM [d] ORDER BY [name]")
                .Select(static r => Text(r["id"])));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        db = Open(singleFile);
        try
        {
            db.ExecuteSQL("INSERT INTO [z] ([name]) VALUES ('c')");
            db.ExecuteSQL("INSERT INTO [d] ([name]) VALUES ('c')");
            Assert.Equal(["0", "5", "10"], db.ExecuteQuery("SELECT [id] FROM [z] ORDER BY [name]")
                .Select(static r => Text(r["id"])));
            Assert.Equal(["10", "8", "6"], db.ExecuteQuery("SELECT [id] FROM [d] ORDER BY [name]")
                .Select(static r => Text(r["id"])));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void TsqlBatchSplitter_HandlesRepeatCountsCommentsAndQuotes()
    {
        Assert.False(TsqlBatchSplitter.TrySplit("SELECT 1", out var none));
        Assert.Empty(none);
        Assert.False(TsqlBatchSplitter.TrySplit("SELECT 'a\nGO\nb'", out _));
        Assert.False(TsqlBatchSplitter.TrySplit("SELECT \"a\nGO\nb\"", out _));
        Assert.False(TsqlBatchSplitter.TrySplit("SELECT 'it''s\nGO\nstill'", out _));
        Assert.False(TsqlBatchSplitter.TrySplit("SELECT 1\n/*\nGO\n*/\nSELECT 2", out _));
        Assert.False(TsqlBatchSplitter.TrySplit("-- GO\nSELECT 1", out _));
        Assert.False(TsqlBatchSplitter.TrySplit("SELECT /* GO */ 1", out _));

        Assert.True(TsqlBatchSplitter.TrySplit("\nGO\nSELECT 1\nGO -- comment\nSELECT 2\nGO\n", out var batches));
        Assert.Equal(["SELECT 1", "SELECT 2"], batches);

        Assert.True(TsqlBatchSplitter.TrySplit("SELECT 1\r\nGO 3\r\nSELECT 2", out var repeated));
        Assert.Equal(["SELECT 1", "SELECT 1", "SELECT 1", "SELECT 2"], repeated);

        Assert.True(TsqlBatchSplitter.TrySplit("SELECT 1\nGO 0\nSELECT 2", out var zeroRepeat));
        Assert.Equal(["SELECT 1", "SELECT 2"], zeroRepeat);
    }

    [Theory]
    [InlineData("yy,yyyy,year,years")]
    [InlineData("qq,q,quarter,quarters")]
    [InlineData("mm,m,month,months")]
    [InlineData("wk,ww,week,weeks")]
    [InlineData("dd,d,day,dayofyear,days")]
    [InlineData("hh,hour,hours")]
    [InlineData("mi,n,minute,minutes")]
    [InlineData("ss,s,second,seconds")]
    [InlineData("ms,millisecond,milliseconds")]
    public void TsqlFunctions_DatePartAliases_Work(string aliases)
    {
        var db = Open(singleFile: false);
        try
        {
            foreach (string unit in aliases.Split(','))
            {
                var value = Text(db.ExecuteQuery(
                    $"SELECT DATEDIFF({unit}, '2026-01-01', DATEADD({unit}, 1, '2026-01-01')) AS v").Single()["v"]);
                Assert.Equal("1", value);
            }
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void TsqlFunctions_CoverMicrosecondsNullsAliasesAndHelpers()
    {
        var db = Open(singleFile: false);
        try
        {
            foreach (string unit in new[] { "mcs", "microsecond", "microseconds" })
            {
                var value = Text(db.ExecuteQuery(
                    $"SELECT DATEDIFF(second, '2026-01-01', DATEADD({unit}, 1000000, '2026-01-01')) AS v").Single()["v"]);
                Assert.Equal("1", value);
            }

            var basics = db.ExecuteQuery(
                "SELECT LEN('abc') AS l, LEN(NULL) AS ln, ISNULL(NULL, 'x') AS i1, ISNULL('y', 'x') AS i2, " +
                "SCHEMA_NAME(1) AS s1, SCHEMA_NAME(4) AS s4, SCHEMA_NAME(NULL) AS sn, " +
                "TYPE_NAME(56) AS t1, TYPE_NAME(48) AS t2, TYPE_NAME(127) AS t3, TYPE_NAME(231) AS t4, " +
                "TYPE_NAME(239) AS t5, TYPE_NAME(61) AS t6, TYPE_NAME(42) AS t7, TYPE_NAME(104) AS t8, " +
                "TYPE_NAME(62) AS t9, TYPE_NAME(59) AS t10, TYPE_NAME(106) AS t11, TYPE_NAME(108) AS t12, " +
                "TYPE_NAME(36) AS t13, TYPE_NAME(165) AS t14, TYPE_NAME(173) AS t15, TYPE_NAME(999) AS t16, " +
                "TYPE_NAME(NULL) AS t17, OBJECT_ID(NULL) AS o1, OBJECT_ID('missing') AS o2, DB_NAME() AS db, DB_NAME(1) AS db1")
                .Single();
            Assert.Equal("3||x|y|dbo||", string.Join('|', new[]
            {
                "l", "ln", "i1", "i2", "s1", "s4", "sn",
            }.Select(column => Text(basics[column]))));
            Assert.Equal(
                "int|int|bigint|nvarchar|nvarchar|datetime|datetime|bit|float|float|decimal|decimal|uniqueidentifier|varbinary|varbinary||",
                string.Join('|', Enumerable.Range(1, 17).Select(index => Text(basics[$"t{index}"]))));
            Assert.Equal("|", $"{Text(basics["o1"])}|{Text(basics["o2"])}");
            Assert.False(string.IsNullOrWhiteSpace(Text(basics["db"])));
            Assert.Equal(Text(basics["db"]), Text(basics["db1"]));

            var nulls = db.ExecuteQuery(
                "SELECT DATEADD(day, NULL, '2026-01-01') AS a, DATEADD(day, 1, NULL) AS b, " +
                "DATEDIFF(day, NULL, '2026-01-01') AS c, DATEDIFF(day, '2026-01-01', NULL) AS d").Single();
            Assert.Equal("|||", string.Join('|', new[]
            {
                "a", "b", "c", "d",
            }.Select(column => Text(nulls[column]))));

            Assert.ThrowsAny<Exception>(() => db.ExecuteQuery("SELECT DATEADD(foo, 1, '2026-01-01') AS v"));
            Assert.ThrowsAny<Exception>(() => db.ExecuteQuery("SELECT DATEDIFF(foo, '2026-01-01', '2026-01-02') AS v"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TsqlCatalog_EmptyAndQuotedObjectsAndProcedures_Work(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            Assert.Empty(db.ExecuteQuery("SELECT name FROM sys.tables"));
            Assert.Empty(db.ExecuteQuery("SELECT name FROM sys.views"));
            Assert.Empty(db.ExecuteQuery("SELECT name FROM sys.indexes"));
            Assert.Empty(db.ExecuteQuery("SELECT name FROM sys.procedures"));
            Assert.Empty(db.ExecuteQuery("SELECT name FROM sys.columns"));
            Assert.Equal(["INFORMATION_SCHEMA", "dbo", "sys"], db.ExecuteQuery("SELECT name FROM sys.schemas ORDER BY name")
                .Select(static r => Text(r["name"])));
            Assert.Equal(["1|master", "2|SharpCoreDB"], db.ExecuteQuery(
                "SELECT database_id, name FROM sys.databases ORDER BY database_id")
                .Select(static r => $"{r["database_id"]}|{r["name"]}"));
            Assert.Equal(9, db.ExecuteQuery("SELECT name FROM sys.types").Count);

            var empty = db.ExecuteQuery(
                "SELECT OBJECT_ID('missing') AS o, SCHEMA_NAME(4) AS s, TYPE_NAME(999) AS t, OBJECT_ID(NULL) AS n").Single();
            Assert.Equal("|||", string.Join('|', new[]
            {
                "o", "s", "t", "n",
            }.Select(column => Text(empty[column]))));

            db.ExecuteSQL("CREATE TABLE [my table] ([id] INTEGER IDENTITY(1,1) PRIMARY KEY, [name] TEXT)");
            db.ExecuteSQL("CREATE VIEW [my view] AS SELECT [id] FROM [my table]");
            db.ExecuteSQL("CREATE PROCEDURE [my proc] @id INTEGER BEGIN UPDATE [my table] SET [name] = 'x' WHERE [id] = @id END");
            db.ExecuteSQL("CREATE UNIQUE INDEX [ix name] ON [my table] ([name])");

            Assert.Equal(["my view"], db.ExecuteQuery("SELECT name FROM sys.views")
                .Select(static r => Text(r["name"])));
            Assert.Equal(["my proc"], db.ExecuteQuery("SELECT name FROM sys.procedures")
                .Select(static r => Text(r["name"])));
            Assert.Equal(
                ["my proc|P|SQL_STORED_PROCEDURE", "my table|U|USER_TABLE", "my view|V|VIEW"],
                db.ExecuteQuery("SELECT name, type, type_desc FROM sys.objects")
                    .Select(static r => $"{r["name"]}|{r["type"]}|{r["type_desc"]}")
                    .OrderBy(static value => value, StringComparer.Ordinal));
            // Since issue #937 sys.indexes is SQL Server's shape: the primary key's index is a row of its own
            // (index_id 1), so the declared index is the second row of the table.
            Assert.Equal(["my table_pkey|1", "ix name|1"], db.ExecuteQuery(
                "SELECT name, is_unique FROM sys.indexes WHERE table_name = 'my table' ORDER BY index_id")
                .Select(static r => $"{r["name"]}|{r["is_unique"]}"));

            string tableId = Text(db.ExecuteQuery("SELECT object_id FROM sys.tables WHERE name = 'my table'").Single()["object_id"]);
            string viewId = Text(db.ExecuteQuery("SELECT object_id FROM sys.views WHERE name = 'my view'").Single()["object_id"]);
            string procId = Text(db.ExecuteQuery("SELECT object_id FROM sys.procedures WHERE name = 'my proc'").Single()["object_id"]);
            Assert.Equal(tableId, Text(db.ExecuteQuery("SELECT OBJECT_ID('my table') AS oid").Single()["oid"]));
            Assert.Equal(tableId, Text(db.ExecuteQuery("SELECT OBJECT_ID('dbo.[my table]') AS oid").Single()["oid"]));
            Assert.Equal(viewId, Text(db.ExecuteQuery("SELECT OBJECT_ID('my view') AS oid").Single()["oid"]));
            Assert.Equal(procId, Text(db.ExecuteQuery("SELECT OBJECT_ID('my proc') AS oid").Single()["oid"]));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TsqlTopDistinctOutputSemicolonAndCommaFrom_Work(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE [o3] ([id] INTEGER, [name] TEXT)");
            db.ExecuteSQL("INSERT INTO [o3] ([id], [name]) VALUES (1, 'a'), (2, 'b'), (2, 'b')");
            Assert.Equal(["1"], db.ExecuteQuery("SELECT DISTINCT TOP 1 [id] FROM [o3] ORDER BY [id]")
                .Select(static r => Text(r["id"])));
            Assert.Equal(["2"], db.ExecuteQuery("SELECT TOP 1 [id] FROM [o3] ORDER BY [id] DESC;")
                .Select(static r => Text(r["id"])));

            Assert.Equal("3", Text(db.ExecuteQuery(
                "INSERT INTO [o3] ([id], [name]) OUTPUT INSERTED.[id] VALUES (3, 'c');").Single()["id"]));
            Assert.Equal("3", Text(db.ExecuteQuery(
                "UPDATE [o3] SET [name] = 'z' OUTPUT INSERTED.[id] WHERE [id] = 3").Single()["id"]));
            Assert.Equal("3", Text(db.ExecuteQuery(
                "DELETE FROM [o3] OUTPUT DELETED.[id] WHERE [id] = 3;").Single()["id"]));

            db.ExecuteSQL("CREATE TABLE [mt2] ([id] INTEGER, [name] TEXT, [extra] TEXT)");
            db.ExecuteSQL("CREATE TABLE [ms2] ([id] INTEGER, [name] TEXT)");
            db.ExecuteSQL("INSERT INTO [mt2] ([id], [name], [extra]) VALUES (1, 'a', 'e'), (2, 'b', 'e')");
            db.ExecuteSQL("INSERT INTO [ms2] ([id], [name]) VALUES (1, 'x'), (2, 'y')");
            db.ExecuteSQL(
                "UPDATE [mt2] SET [name] = [ms2].[name], [extra] = 'x' FROM [mt2], [ms2] " +
                "WHERE [mt2].[id] = [ms2].[id]");
            Assert.Equal(["1|x|x", "2|y|x"], db.ExecuteQuery("SELECT [id], [name], [extra] FROM [mt2] ORDER BY [id]")
                .Select(static r => $"{r["id"]}|{r["name"]}|{r["extra"]}"));

            db.ExecuteSQL(
                "DELETE [mt2] FROM [mt2], [ms2] WHERE [mt2].[id] = [ms2].[id] AND [mt2].[id] = 2");
            Assert.Equal(["1"], db.ExecuteQuery("SELECT [id] FROM [mt2]").Select(static r => Text(r["id"])));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void TsqlVariablesConvertAndSystemVariables_CoverBranches()
    {
        var db = Open(singleFile: false);
        try
        {
            db.ExecuteSQL("CREATE TABLE [vc] ([id] INTEGER, [name] TEXT)");
            db.ExecuteSQL("INSERT INTO [vc] ([name]) VALUES ('a')");
            Assert.Equal("1", Text(db.ExecuteQuery("SELECT @@ROWCOUNT AS r").Single()["r"]));

            var row = db.ExecuteQuery(
                "SELECT CONVERT(VARCHAR(10), 123) AS a, CONVERT(BIGINT, '7') AS b, " +
                "CONVERT(REAL, '1.5') AS c, CONVERT(DATETIME, '2026-01-01') AS d, " +
                "CONVERT(UNIQUEIDENTIFIER, 'x') AS e, CONVERT(NCHAR, 5) AS f").Single();
            Assert.Equal("123|7|1.5", $"{Text(row["a"])}|{Text(row["b"])}|{Text(row["c"])}");
            Assert.StartsWith("2026-01-01", Text(row["d"]));
            Assert.Equal("x|5", $"{Text(row["e"])}|{Text(row["f"])}");

            db.ExecuteSQL("DECLARE @a INT, @b VARCHAR(10) = 'hi'");
            Assert.Equal("hi", Text(db.ExecuteQuery("SELECT @b AS b").Single()["b"]));
            Assert.Equal("", Text(db.ExecuteQuery("SELECT @a AS a").Single()["a"]));
            Assert.Equal("@a", Text(db.ExecuteQuery("SELECT '@a' AS s").Single()["s"]));

            db.ExecuteSQL("DECLARE @c INT = 1, @d INT = @c + 1");
            Assert.Equal("2", Text(db.ExecuteQuery("SELECT @d AS d").Single()["d"]));
            db.ExecuteSQL("SET @d = @d * 3");
            Assert.Equal("6", Text(db.ExecuteQuery("SELECT @d AS d").Single()["d"]));

            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("DECLARE bad INT = 1"));
            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("SET @ = 1"));
            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("SET @x"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }
}
