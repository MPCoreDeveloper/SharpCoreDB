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
        [.. rows.Select(row => Convert.ToString(row[column], System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty)];
}
