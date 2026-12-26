// <copyright file="TsqlQuerySyntaxTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Linq;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// T-SQL query spellings (spec 013 FR-9, issue #941): <c>N'…'</c> Unicode string literals and
/// <c>SELECT … INTO &lt;table&gt;</c>. The rewrites are quote-aware, so an <c>N</c> that is data and an
/// <c>INTO</c> inside a literal or a nested query are left alone; <c>INTO #temp</c> is refused by name because the
/// engine has no temporary tables.
/// </summary>
public sealed class TsqlQuerySyntaxTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnicodeStringLiteral_KeepsItsValue(bool singleFile)
    {
        Run(singleFile, db =>
        {
            db.ExecuteSQL("CREATE TABLE [t] ([id] INT PRIMARY KEY, [name] TEXT)");
            db.ExecuteSQL("INSERT INTO [t] ([id], [name]) VALUES (1, N'abc'), (2, 'plain')");

            Assert.Equal(["abc"], Text(db.ExecuteQuery("SELECT [name] FROM [t] WHERE [name] = N'abc'"), "name"));
            Assert.Equal(["abc"], Text(db.ExecuteQuery("SELECT N'abc' AS v"), "v"));

            // An N before a quote inside a literal is data, and a bracketed name starting with N keeps its name.
            Assert.Equal(["xN'y"], Text(db.ExecuteQuery("SELECT 'xN''y' AS v"), "v"));
            db.ExecuteSQL("INSERT INTO [t] ([id], [name]) VALUES (3, 'N''quoted''')");
            Assert.Equal(["N'quoted'"], Text(db.ExecuteQuery("SELECT [name] FROM [t] WHERE [id] = 3"), "name"));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SelectInto_CreatesTheTableWithItsRows(bool singleFile)
    {
        Run(singleFile, db =>
        {
            db.ExecuteSQL("CREATE TABLE [t] ([id] INT PRIMARY KEY, [name] TEXT)");
            db.ExecuteSQL("INSERT INTO [t] ([id], [name]) VALUES (1, 'a'), (2, 'b')");

            db.ExecuteSQL("SELECT [id], [name] INTO [copy] FROM [t]");

            Assert.Equal(["1", "2"], Text(db.ExecuteQuery("SELECT [id] FROM [copy] ORDER BY [id]"), "id"));
            Assert.Equal(["a", "b"], Text(db.ExecuteQuery("SELECT [name] FROM [copy] ORDER BY [id]"), "name"));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SelectInto_TempTableIsRefusedByName(bool singleFile)
    {
        Run(singleFile, db =>
        {
            db.ExecuteSQL("CREATE TABLE [t] ([id] INT PRIMARY KEY)");

            var ex = Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("SELECT [id] INTO #stage FROM [t]"));
            Assert.Contains("#stage", ex.Message, StringComparison.Ordinal);
            Assert.Contains("temporary", ex.Message, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CrossApply_AndOuterApply_AnswerAsSqlServerDoes(bool singleFile)
    {
        Run(singleFile, db =>
        {
            db.ExecuteSQL("CREATE TABLE [t] ([id] INT PRIMARY KEY, [name] TEXT)");
            db.ExecuteSQL("INSERT INTO [t] ([id], [name]) VALUES (1, 'a'), (2, 'b'), (3, 'c')");

            // CROSS APPLY: one row per inner row the applied subquery returns for that outer row.
            var cross = db.ExecuteQuery(
                "SELECT [t].[id], x.[v] FROM [t] CROSS APPLY (SELECT [t].[id] * 10 AS [v]) x ORDER BY [t].[id]");
            Assert.Equal(["10", "20", "30"], Text(cross, "v"));

            // A subquery that returns nothing for an outer row drops that row in the CROSS form...
            var crossEmpty = db.ExecuteQuery(
                "SELECT [t].[id] FROM [t] CROSS APPLY (SELECT 1 AS [v] WHERE [t].[id] > 1) x ORDER BY [t].[id]");
            Assert.Equal(["2", "3"], Text(crossEmpty, "id"));

            // ...and keeps it with NULLs in the OUTER form.
            var outer = db.ExecuteQuery(
                "SELECT [t].[id], x.[v] FROM [t] OUTER APPLY (SELECT 1 AS [v] WHERE [t].[id] > 1) x ORDER BY [t].[id]");
            Assert.Equal(["1", "2", "3"], Text(outer, "id"));
            Assert.Equal(["NULL", "1", "1"], Text(outer, "v"));

            // The applied subquery can read the outer row's columns (the lateral part).
            var correlated = db.ExecuteQuery(
                "SELECT [t].[id], x.[name] AS [copy] FROM [t] OUTER APPLY (SELECT [t].[name] FROM [t] n WHERE n.[id] = [t].[id] AND [t].[id] = 2) x ORDER BY [t].[id]");
            Assert.Equal(["NULL", "b", "NULL"], Text(correlated, "copy"));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TopPercent_CountsInSqlServersRounding(bool singleFile)
    {
        Run(singleFile, db =>
        {
            db.ExecuteSQL("CREATE TABLE [t] ([id] INT PRIMARY KEY)");
            db.ExecuteSQL("INSERT INTO [t] ([id]) VALUES (1),(2),(3),(4),(5),(6),(7),(8),(9),(10)");

            // SQL Server: "fractional values are rounded up to the next integer value" — 2 % of 10 is one row,
            // 15 % of 10 is two.
            Assert.Equal(["1"], Text(db.ExecuteQuery("SELECT TOP 2 PERCENT [id] FROM [t] ORDER BY [id]"), "id"));
            Assert.Equal(["1", "2"], Text(db.ExecuteQuery("SELECT TOP 15 PERCENT [id] FROM [t] ORDER BY [id]"), "id"));
            Assert.Equal(10, db.ExecuteQuery("SELECT TOP 100 PERCENT [id] FROM [t] ORDER BY [id]").Count());
            Assert.Empty(db.ExecuteQuery("SELECT TOP 0 PERCENT [id] FROM [t] ORDER BY [id]"));

            // The parenthesised form and the un-ordered query count the same way.
            Assert.Equal(2, db.ExecuteQuery("SELECT TOP (15) PERCENT [id] FROM [t]").Count());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TopWithTies_KeepsTheRowsTiedOnTheOrderKey(bool singleFile)
    {
        Run(singleFile, db =>
        {
            db.ExecuteSQL("CREATE TABLE [s] ([id] INT PRIMARY KEY, [k] INT)");
            db.ExecuteSQL("INSERT INTO [s] ([id], [k]) VALUES (1, 1), (2, 2), (3, 2), (4, 3)");

            // TOP 2 WITH TIES keeps the third row: k = 2 ties with the second row on the ORDER BY key.
            Assert.Equal(
                ["1", "2", "3"],
                Text(db.ExecuteQuery("SELECT TOP 2 WITH TIES [id], [k] FROM [s] ORDER BY [k]"), "id"));

            // A boundary with no tie stops at the count.
            Assert.Equal(["1"], Text(db.ExecuteQuery("SELECT TOP 1 WITH TIES [id] FROM [s] ORDER BY [k]"), "id"));

            // SQL Server refuses WITH TIES without the ordering that defines the tie.
            var ex = Assert.ThrowsAny<Exception>(() => db.ExecuteQuery("SELECT TOP 2 WITH TIES [id] FROM [s]"));
            Assert.Contains(
                "not allowed without a corresponding ORDER BY clause",
                ex.Message,
                StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UpdateTop_AndDeleteTop_TouchAtMostTheNamedRows(bool singleFile)
    {
        Run(singleFile, db =>
        {
            db.ExecuteSQL("CREATE TABLE [t] ([id] INT PRIMARY KEY, [v] TEXT)");
            db.ExecuteSQL("INSERT INTO [t] ([id], [v]) VALUES (1, 'a'), (2, 'b'), (3, 'c')");

            // UPDATE TOP (n): exactly one row is updated, the others keep their value.
            db.ExecuteSQL("UPDATE TOP (1) [t] SET [v] = 'x'");
            Assert.Equal(1, db.ExecuteQuery("SELECT [id] FROM [t] WHERE [v] = 'x'").Count());
            Assert.Equal(2, db.ExecuteQuery("SELECT [id] FROM [t] WHERE [v] <> 'x'").Count());

            // With a WHERE clause and the un-parenthesised count.
            db.ExecuteSQL("UPDATE TOP 1 [t] SET [v] = 'y' WHERE [v] <> 'x'");
            Assert.Equal(1, db.ExecuteQuery("SELECT [id] FROM [t] WHERE [v] = 'y'").Count());

            // DELETE TOP (1) FROM t removes one row; DELETE TOP n t (no FROM) works too.
            db.ExecuteSQL("DELETE TOP (1) FROM [t]");
            Assert.Equal(2, db.ExecuteQuery("SELECT [id] FROM [t]").Count());
            db.ExecuteSQL("DELETE TOP 5 [t]");
            Assert.Empty(db.ExecuteQuery("SELECT [id] FROM [t]"));

            // A TOP larger than the matched set deletes what matches and no more.
            db.ExecuteSQL("INSERT INTO [t] ([id], [v]) VALUES (1, 'a'), (2, 'b'), (3, 'c')");
            db.ExecuteSQL("DELETE TOP (10) FROM [t] WHERE [v] = 'b'");
            Assert.Equal(2, db.ExecuteQuery("SELECT [id] FROM [t]").Count());

            // The subquery route (WHERE … IN (SELECT …)) is limited the same way.
            db.ExecuteSQL("CREATE TABLE [u] ([id] INT PRIMARY KEY)");
            db.ExecuteSQL("INSERT INTO [u] ([id]) VALUES (1), (2), (3)");
            db.ExecuteSQL("DELETE TOP (1) FROM [u] WHERE [id] IN (SELECT [id] FROM [u])");
            Assert.Equal(2, db.ExecuteQuery("SELECT [id] FROM [u]").Count());
        });
    }

    [Fact]
    public void RewriteTopOnDml_TurnsTopIntoATrailingLimit()
    {
        Assert.Equal("UPDATE [t] SET [v] = 'x' LIMIT 1", SharpCoreDB.Services.TsqlQuerySyntax.RewriteTopOnDml("UPDATE TOP (1) [t] SET [v] = 'x'"));
        Assert.Equal("DELETE FROM [t] WHERE [v] = 'a' LIMIT 2", SharpCoreDB.Services.TsqlQuerySyntax.RewriteTopOnDml("DELETE TOP (2) FROM [t] WHERE [v] = 'a'"));
        Assert.Equal("DELETE FROM [t] LIMIT 1", SharpCoreDB.Services.TsqlQuerySyntax.RewriteTopOnDml("DELETE TOP 1 [t]"));
        Assert.Equal("SELECT TOP (1) [id] FROM [t]", SharpCoreDB.Services.TsqlQuerySyntax.RewriteTopOnDml("SELECT TOP (1) [id] FROM [t]"));
    }

    [Fact]
    public void ParseUpdate_ReadsTheTrailingLimitAndKeepsTheSetList()
    {
        var parsed = SharpCoreDB.Services.SqlDmlTarget.ParseUpdate("UPDATE [t] SET [v] = 'x' LIMIT 1", allowRowLimit: true);
        Assert.Equal(1, parsed.RowLimit);
        Assert.Equal("[v] = 'x'", parsed.Tail);

        // Without the T-SQL row-limit reading the LIMIT stays leftover text, as before (the other profiles do not
        // read a row-limited UPDATE, and a row-limited DELETE is refused as leftover text — DeleteAliasTests).
        var plain = SharpCoreDB.Services.SqlDmlTarget.ParseUpdate("UPDATE [t] SET [v] = 'x' LIMIT 1");
        Assert.Null(plain.RowLimit);
        Assert.Contains("LIMIT 1", plain.Tail, StringComparison.Ordinal);
    }

    [Fact]
    public void RewriteTop_KeepsEachTopOnItsOwnScope()
    {
        Assert.Equal(
            "SELECT [id] FROM [t] WHERE [id] IN (SELECT [id] FROM [t] ORDER BY [id] DESC LIMIT 1)",
            SharpCoreDB.Services.TsqlQuerySyntax.RewriteTop(
                "SELECT [id] FROM [t] WHERE [id] IN (SELECT TOP 1 [id] FROM [t] ORDER BY [id] DESC)"));
        Assert.Equal("SELECT [id] FROM [t] LIMIT 2", SharpCoreDB.Services.TsqlQuerySyntax.RewriteTop("SELECT TOP 2 [id] FROM [t]"));
        Assert.Equal("SELECT DISTINCT [id] FROM [t] LIMIT 2", SharpCoreDB.Services.TsqlQuerySyntax.RewriteTop("SELECT DISTINCT TOP (2) [id] FROM [t]"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TopInASubquery_LimitsTheSubqueryNotTheOuterStatement(bool singleFile)
    {
        Run(singleFile, db =>
        {
            db.ExecuteSQL("CREATE TABLE [t] ([id] INT PRIMARY KEY)");
            db.ExecuteSQL("INSERT INTO [t] ([id]) VALUES (1), (2), (3)");

            // The inner TOP 1 picks the highest id; the outer statement returns that one row.
            Assert.Equal(["3"], Text(db.ExecuteQuery(
                "SELECT [id] FROM [t] WHERE [id] IN (SELECT TOP 1 [id] FROM [t] ORDER BY [id] DESC)"), "id"));

            // With a TOP on both levels each keeps its own count.
            Assert.Equal(["3"], Text(db.ExecuteQuery(
                "SELECT TOP 1 [id] FROM [t] WHERE [id] IN (SELECT TOP 2 [id] FROM [t] ORDER BY [id] DESC) ORDER BY [id] DESC"), "id"));

            // A TOP on one arm of a set operation stays on that arm: 1 row from the first arm plus all 3 rows.
            Assert.Equal(4, db.ExecuteQuery("SELECT TOP 1 [id] FROM [t] UNION ALL SELECT [id] FROM [t]").Count);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PlainSelectWithIntoInALiteral_IsNotRewritten(bool singleFile)
    {
        Run(singleFile, db =>
        {
            db.ExecuteSQL("CREATE TABLE [t] ([id] INT PRIMARY KEY, [name] TEXT)");
            db.ExecuteSQL("INSERT INTO [t] ([id], [name]) VALUES (1, 'INTO #x')");

            Assert.Equal(["INTO #x"], Text(db.ExecuteQuery("SELECT [name] FROM [t] WHERE [name] = 'INTO #x'"), "name"));
            Assert.Equal(["a INTO b"], Text(db.ExecuteQuery("SELECT 'a INTO b' AS v"), "v"));
        });
    }

    private static void Run(bool singleFile, Action<IDatabase> body)
    {
        using var host = new DialectProfileTestHost("SCDB_TsqlQuerySyntax", "tsqlquerysyntax");
        var db = host.Open(SqlDialectKind.TSql, singleFile);
        try
        {
            body(db);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static string[] Text(System.Collections.Generic.IEnumerable<System.Collections.Generic.Dictionary<string, object>> rows, string column) =>
        [.. rows.Select(row => row[column] is null or DBNull
            ? "NULL"
            : Convert.ToString(row[column], System.Globalization.CultureInfo.InvariantCulture) ?? "NULL")];
}
