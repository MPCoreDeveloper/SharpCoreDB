// <copyright file="TsqlProfileTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using System;
using System.IO;
using System.Linq;
using System.Globalization;
using Xunit;

/// <summary>Phase 4 T-SQL profile: brackets, TOP, IDENTITY, OUTPUT, DECLARE/@variables, GO, functions and errors.</summary>
public sealed class TsqlProfileTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_TSql_{Guid.NewGuid():N}");

    public TsqlProfileTests()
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

    private IDatabase Open(bool singleFile) => _factory.Create(
        Path.Combine(_root, singleFile ? "tsql.scdb" : "tsqldir"), "pw",
        config: new DatabaseConfig { SqlDialect = SqlDialectKind.TSql });

    private static string Text(object? value) => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "NULL";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TsqlBracketsTopAndOffsetFetch_Work(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE [t] ([id] INTEGER, [name] TEXT)");
            db.ExecuteSQL("INSERT INTO [t] ([id], [name]) VALUES (1, 'a'), (2, 'b'), (3, 'c')");
            Assert.Equal(["1|a", "2|b"], db.ExecuteQuery("SELECT TOP 2 [id], [name] FROM [t] ORDER BY [id]")
                .Select(static r => $"{r["id"]}|{r["name"]}"));
            Assert.Equal(["3"], db.ExecuteQuery("SELECT TOP (1) [id] FROM [t] ORDER BY [id] DESC")
                .Select(static r => Text(r["id"])));
            Assert.Equal(["2"], db.ExecuteQuery(
                "SELECT [id] FROM [t] ORDER BY [id] OFFSET 1 ROWS FETCH NEXT 1 ROWS ONLY")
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
    public void TsqlIdentityOutputAndScopeIdentity_Work(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE [items] ([id] INTEGER IDENTITY(1,1) PRIMARY KEY, [name] TEXT)");
            var inserted = db.ExecuteQuery(
                "INSERT INTO [items] ([name]) OUTPUT INSERTED.[id], INSERTED.[name] VALUES ('a')").Single();
            Assert.Equal("1|a", $"{Text(inserted["id"])}|{Text(inserted["name"])}");
            db.ExecuteSQL("INSERT INTO [items] ([name]) VALUES ('b')");
            var ids = db.ExecuteQuery("SELECT [id] FROM [items] ORDER BY [id]").Select(static r => Text(r["id"]));
            Assert.Equal(["1", "2"], ids);
            var identity = db.ExecuteQuery("SELECT SCOPE_IDENTITY() AS s, @@IDENTITY AS i").Single();
            Assert.Equal("2|2", $"{Text(identity["s"])}|{Text(identity["i"])}");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TsqlDeclaredVariablesAndGoBatches_Work(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("DECLARE @x INT = 5");
            Assert.Equal("5", Text(db.ExecuteQuery("SELECT @x AS v").Single()["v"]));
            db.ExecuteSQL("SET @x = @x + 2");
            Assert.Equal("7", Text(db.ExecuteQuery("SELECT @x AS v").Single()["v"]));
            db.ExecuteSQL("DECLARE @s VARCHAR(10) = 'hi'");
            Assert.Equal("hi!", Text(db.ExecuteQuery("SELECT @s + '!' AS s").Single()["s"]));

            db.ExecuteSQL("CREATE TABLE [g] ([id] INTEGER)");
            db.ExecuteSQL("INSERT INTO [g] ([id]) VALUES (1)\nGO\nINSERT INTO [g] ([id]) VALUES (2)");
            Assert.Equal(["1", "2"], db.ExecuteQuery("SELECT [id] FROM [g] ORDER BY [id]")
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
    public void TsqlFunctionsAndErrorWording_Work(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            var row = db.ExecuteQuery(
                "SELECT LEN('abc') AS l, ISNULL(NULL, 'x') AS i, CONVERT(INT, '42') AS c, " +
                "DATEADD(day, 1, '2026-01-01') AS d, DATEDIFF(day, '2026-01-01', '2026-01-03') AS diff, " +
                "GETDATE() AS g").Single();
            Assert.Equal("3|x|42", $"{Text(row["l"])}|{Text(row["i"])}|{Text(row["c"])}");
            Assert.StartsWith("2026-01-02", Text(row["d"]));
            Assert.Equal("2", Text(row["diff"]));
            Assert.False(string.IsNullOrWhiteSpace(Text(row["g"])));

            db.ExecuteSQL("CREATE TABLE [e] ([id] INTEGER)");
            var missingTable = Assert.ThrowsAny<Exception>(() => db.ExecuteQuery("SELECT * FROM [missing]"));
            Assert.Contains("Invalid object name 'missing'.", missingTable.Message);
            var missingColumn = Assert.ThrowsAny<Exception>(() => db.ExecuteQuery("SELECT [nope] FROM [e]"));
            Assert.Contains("Invalid column name 'nope'.", missingColumn.Message);
            var rowid = Assert.ThrowsAny<Exception>(() => db.ExecuteQuery("SELECT rowid FROM [e]"));
            Assert.Contains("Invalid column name 'rowid'.", rowid.Message);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TsqlUpdateDeleteFromAndSysCatalogs_Work(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE [u] ([id] INTEGER, [name] TEXT)");
            db.ExecuteSQL("CREATE TABLE [src] ([id] INTEGER, [name] TEXT)");
            db.ExecuteSQL("INSERT INTO [u] ([id], [name]) VALUES (1, 'a'), (2, 'b')");
            db.ExecuteSQL("INSERT INTO [src] ([id], [name]) VALUES (1, 'x'), (2, 'y')");
            db.ExecuteSQL("UPDATE [u] SET [u].[name] = [src].[name] FROM [u] JOIN [src] ON [u].[id] = [src].[id] WHERE [u].[id] = 1");
            Assert.Equal(["1|x", "2|b"], db.ExecuteQuery("SELECT [id], [name] FROM [u] ORDER BY [id]")
                .Select(static r => $"{r["id"]}|{r["name"]}"));

            db.ExecuteSQL("DELETE [u] FROM [u] JOIN [src] ON [u].[id] = [src].[id] WHERE [u].[id] = 2");
            Assert.Equal(["1|x"], db.ExecuteQuery("SELECT [id], [name] FROM [u] ORDER BY [id]")
                .Select(static r => $"{r["id"]}|{r["name"]}"));

            Assert.Equal(["src", "u"], db.ExecuteQuery("SELECT name FROM sys.tables ORDER BY name")
                .Select(static r => Text(r["name"])));
            Assert.Equal(["id", "name"], db.ExecuteQuery(
                "SELECT name FROM sys.columns WHERE table_name = 'u' ORDER BY column_id")
                .Select(static r => Text(r["name"])));
            Assert.Equal(["dbo"], db.ExecuteQuery("SELECT name FROM sys.schemas WHERE name = 'dbo'")
                .Select(static r => Text(r["name"])));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TsqlOutputUpdateDeleteMergeAndGoVariables_Work(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE [o] ([id] INTEGER PRIMARY KEY, [name] TEXT)");
            db.ExecuteSQL("INSERT INTO [o] ([id], [name]) VALUES (1, 'a'), (2, 'b')");
            var updated = db.ExecuteQuery(
                "UPDATE [o] SET [name] = 'z' OUTPUT INSERTED.[id], INSERTED.[name] WHERE [id] = 1").Single();
            Assert.Equal("1|z", $"{Text(updated["id"])}|{Text(updated["name"])}");
            var deleted = db.ExecuteQuery(
                "DELETE FROM [o] OUTPUT DELETED.[id] WHERE [id] = 2").Single();
            Assert.Equal("2", Text(deleted["id"]));
            Assert.Equal(["1|z"], db.ExecuteQuery("SELECT [id], [name] FROM [o]")
                .Select(static r => $"{r["id"]}|{r["name"]}"));

            db.ExecuteSQL("CREATE TABLE [mt] ([id] INTEGER PRIMARY KEY, [v] TEXT)");
            db.ExecuteSQL("CREATE TABLE [ms] ([id] INTEGER, [v] TEXT)");
            db.ExecuteSQL("INSERT INTO [mt] ([id], [v]) VALUES (1, 'a')");
            db.ExecuteSQL("INSERT INTO [ms] ([id], [v]) VALUES (1, 'x'), (2, 'y')");
            db.ExecuteSQL(
                "MERGE INTO [mt] USING [ms] ON [mt].[id] = [ms].[id] " +
                "WHEN MATCHED THEN UPDATE SET [v] = [ms].[v] " +
                "WHEN NOT MATCHED THEN INSERT ([id], [v]) VALUES ([ms].[id], [ms].[v])");
            Assert.Equal(["1|x", "2|y"], db.ExecuteQuery("SELECT [id], [v] FROM [mt] ORDER BY [id]")
                .Select(static r => $"{r["id"]}|{r["v"]}"));

            db.ExecuteSQL("CREATE TABLE [gv] ([id] INTEGER)");
            db.ExecuteSQL("DECLARE @gid INT = 7\nGO\nINSERT INTO [gv] ([id]) VALUES (@gid)");
            Assert.Equal(["7"], db.ExecuteQuery("SELECT [id] FROM [gv]").Select(static r => Text(r["id"])));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }
}
