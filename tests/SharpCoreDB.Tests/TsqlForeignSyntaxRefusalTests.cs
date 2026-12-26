// <copyright file="TsqlForeignSyntaxRefusalTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using Xunit;

/// <summary>
/// The T-SQL conflict matrix (spec 010 §4.2, issue #935 FR-2): a construct SQL Server has no syntax for must be
/// refused <b>by name</b> under <c>SqlDialectKind.TSql</c> instead of running as the shared superset — <c>LIMIT</c>,
/// <c>RETURNING</c>, <c>ON CONFLICT</c>, <c>ILIKE</c>, the PostgreSQL <c>::</c> cast, <c>AUTOINCREMENT</c> and
/// <c>PRAGMA</c>. Each refusal names the construct, the active profile and what T-SQL uses instead; the T-SQL spellings
/// (<c>TOP</c>, <c>OFFSET … FETCH</c>, <c>OUTPUT</c>, <c>LIKE</c>, <c>CAST</c>, <c>IDENTITY</c>, <c>sys.*</c>) keep
/// working, and a literal or quoted identifier that happens to spell a refused word is not touched.
/// </summary>
public sealed class TsqlForeignSyntaxRefusalTests
{
    private const string TsqlProfile = "T-SQL profile";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Select_LimitUnderTsqlProfile_IsRefusedNamingTheSpelling(bool singleFile)
    {
        var ex = Assert.ThrowsAny<Exception>(() => RunQuery(singleFile, "SELECT [id] FROM [t] LIMIT 2"));

        Assert.Contains("LIMIT", ex.Message, StringComparison.Ordinal);
        Assert.Contains(TsqlProfile, ex.Message, StringComparison.Ordinal);
        Assert.Contains("TOP", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Insert_ReturningUnderTsqlProfile_IsRefusedNamingTheSpelling(bool singleFile)
    {
        var ex = Assert.ThrowsAny<Exception>(() =>
            RunQuery(singleFile, "INSERT INTO [t] ([id]) VALUES (1) RETURNING [id]"));

        Assert.Contains("RETURNING", ex.Message, StringComparison.Ordinal);
        Assert.Contains(TsqlProfile, ex.Message, StringComparison.Ordinal);
        Assert.Contains("OUTPUT", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Insert_OnConflictUnderTsqlProfile_IsRefusedNamingTheSpelling(bool singleFile)
    {
        var ex = Assert.ThrowsAny<Exception>(() =>
            RunQuery(singleFile, "INSERT INTO [t] ([id]) VALUES (1) ON CONFLICT ([id]) DO NOTHING"));

        Assert.Contains("ON CONFLICT", ex.Message, StringComparison.Ordinal);
        Assert.Contains(TsqlProfile, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Select_IlikeUnderTsqlProfile_IsRefusedNamingTheSpelling(bool singleFile)
    {
        var ex = Assert.ThrowsAny<Exception>(() =>
            RunQuery(singleFile, "SELECT [id] FROM [t] WHERE [name] ILIKE 'a%'"));

        Assert.Contains("ILIKE", ex.Message, StringComparison.Ordinal);
        Assert.Contains(TsqlProfile, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Select_PostgresCastUnderTsqlProfile_IsRefusedNamingTheSpelling(bool singleFile)
    {
        var ex = Assert.ThrowsAny<Exception>(() => RunQuery(singleFile, "SELECT '42'::INT AS v"));

        Assert.Contains("::", ex.Message, StringComparison.Ordinal);
        Assert.Contains(TsqlProfile, ex.Message, StringComparison.Ordinal);
        Assert.Contains("CAST", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreateTable_AutoincrementUnderTsqlProfile_IsRefusedNamingTheSpelling(bool singleFile)
    {
        var ex = Assert.ThrowsAny<Exception>(() =>
            RunQuery(singleFile, "CREATE TABLE [auto] ([id] INTEGER PRIMARY KEY AUTOINCREMENT, [v] TEXT)"));

        Assert.Contains("AUTOINCREMENT", ex.Message, StringComparison.Ordinal);
        Assert.Contains(TsqlProfile, ex.Message, StringComparison.Ordinal);
        Assert.Contains("IDENTITY", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Pragma_UnderTsqlProfile_IsRefusedNamingTheSpelling(bool singleFile)
    {
        var ex = Assert.ThrowsAny<Exception>(() => RunQuery(singleFile, "PRAGMA table_info([t])"));

        Assert.Contains("PRAGMA", ex.Message, StringComparison.Ordinal);
        Assert.Contains(TsqlProfile, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TsqlSpellings_KeepWorkingBesideTheRefusals(bool singleFile)
    {
        using var host = new DialectProfileTestHost("SCDB_TsqlRefusalOk", "refusalok");
        var db = host.Open(SqlDialectKind.TSql, singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE [t] ([id] INTEGER IDENTITY(1,1) PRIMARY KEY, [name] TEXT, [limit] INTEGER)");
            db.ExecuteSQL("INSERT INTO [t] ([name], [limit]) VALUES ('a', 1), ('b', 2)");

            Assert.Equal(["1"], Text(db.ExecuteQuery("SELECT TOP 1 [id] FROM [t] ORDER BY [id]"), "id"));
            Assert.Equal(["2"], Text(db.ExecuteQuery(
                "SELECT [id] FROM [t] ORDER BY [id] OFFSET 1 ROWS FETCH NEXT 1 ROWS ONLY"), "id"));
            Assert.Equal(["3"], Text(db.ExecuteQuery(
                "INSERT INTO [t] ([name]) OUTPUT INSERTED.[id] VALUES ('c')"), "id"));
            Assert.Equal(["a"], Text(db.ExecuteQuery(
                "SELECT [name] FROM [t] WHERE [name] LIKE 'a%' ORDER BY [id]"), "name"));
            Assert.Equal(["42"], Text(db.ExecuteQuery("SELECT CAST('42' AS INTEGER) AS v"), "v"));

            // A literal and a bracketed identifier that spell a refused word are data, not syntax.
            Assert.Equal(["LIMIT 2"], Text(db.ExecuteQuery("SELECT 'LIMIT 2' AS v"), "v"));
            Assert.Equal(["1"], Text(db.ExecuteQuery("SELECT [limit] FROM [t] WHERE [id] = 1"), "limit"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void NativeProfile_KeepsAcceptingTheSqliteSpellings()
    {
        using var host = new DialectProfileTestHost("SCDB_NativeRefusalOk", "nativeok");
        var db = host.Open(SqlDialectKind.Native, singleFile: false);
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT)");
            db.ExecuteSQL("INSERT INTO t (id, name) VALUES (1, 'a'), (2, 'b')");

            Assert.Equal(["1"], Text(db.ExecuteQuery("SELECT id FROM t ORDER BY id LIMIT 1"), "id"));
            Assert.NotEmpty(db.ExecuteQuery("PRAGMA table_info(t)"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static string[] Text(System.Collections.Generic.IEnumerable<System.Collections.Generic.Dictionary<string, object>> rows, string column) =>
        [.. System.Linq.Enumerable.Select(rows, row => Convert.ToString(row[column], System.Globalization.CultureInfo.InvariantCulture) ?? "NULL")];

    private static void RunQuery(bool singleFile, string sql)
    {
        using var host = new DialectProfileTestHost("SCDB_TsqlRefusal", "refusal");
        var db = host.Open(SqlDialectKind.TSql, singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE [t] ([id] INTEGER, [name] TEXT)");
            db.ExecuteSQL("INSERT INTO [t] ([id], [name]) VALUES (1, 'a')");
            db.ExecuteQuery(sql);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }
}
