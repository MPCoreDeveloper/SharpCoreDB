// <copyright file="TsqlTableHintTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Linq;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// T-SQL table and query hints (spec 013 FR-7, issue #938): <c>WITH (NOLOCK)</c> and the other hints that ask for a
/// weaker guarantee than the engine already gives are honest no-ops, a hint that promises a lock or an access path the
/// engine cannot give is refused by name, <c>INDEX(ix)</c> is validated against the table's indexes and <c>OPTION
/// ( … )</c> has its own allow-list. Every hint is stripped before the statement reaches the evaluator, so a hint
/// never changes a result row.
/// </summary>
public sealed class TsqlTableHintTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NoOpHints_ReturnTheSameRows_AsTheHintFreeStatement(bool singleFile)
    {
        Run(singleFile, db =>
        {
            db.ExecuteSQL("CREATE TABLE [Orders] ([id] INT PRIMARY KEY, [v] TEXT)");
            db.ExecuteSQL("INSERT INTO [Orders] ([id], [v]) VALUES (1, 'a'), (2, 'b')");

            Assert.Equal(["2"], Text(db.ExecuteQuery("SELECT [id] FROM [Orders] WHERE [v] = 'b'"), "id"));

            foreach (string sql in new[]
            {
                "SELECT [id] FROM [Orders] WITH (NOLOCK) WHERE [v] = 'b'",
                "SELECT [id] FROM [Orders] WITH (NOLOCK, ROWLOCK) WHERE [v] = 'b'",
                "SELECT [id] FROM [Orders] WITH (READUNCOMMITTED) WHERE [v] = 'b'",
                "SELECT [id] FROM [Orders] WITH (READCOMMITTED) WHERE [v] = 'b'",
                "SELECT [id] FROM [Orders] WITH (ROWLOCK, NOWAIT) WHERE [v] = 'b'",
                "SELECT [id] FROM [Orders] (NOLOCK) WHERE [v] = 'b'",
            })
            {
                Assert.Equal(["2"], Text(db.ExecuteQuery(sql), "id"));
            }

            // The hint does not swallow the WHERE of an UPDATE or a DELETE.
            db.ExecuteSQL("UPDATE [Orders] WITH (ROWLOCK) SET [v] = 'c' WHERE [id] = 1");
            Assert.Equal(["c"], Text(db.ExecuteQuery("SELECT [v] FROM [Orders] WHERE [id] = 1"), "v"));

            db.ExecuteSQL("DELETE FROM [Orders] WITH (ROWLOCK) WHERE [id] = 2");
            Assert.Equal(["1"], Text(db.ExecuteQuery("SELECT [id] FROM [Orders] ORDER BY [id]"), "id"));

            // A hint on a joined table keeps the ON clause and the alias.
            db.ExecuteSQL("INSERT INTO [Orders] ([id], [v]) VALUES (2, 'b')");
            Assert.Equal(2, db.ExecuteQuery(
                "SELECT o.[id] FROM [Orders] AS o JOIN [Orders] AS o2 WITH (NOLOCK) ON o2.[id] = o.[id]").Count);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LockPromisingHints_AreRefusedByName(bool singleFile)
    {
        Run(singleFile, db =>
        {
            db.ExecuteSQL("CREATE TABLE [Orders] ([id] INT PRIMARY KEY)");

            foreach (string hint in new[] { "UPDLOCK", "XLOCK", "HOLDLOCK", "TABLOCK", "TABLOCKX", "PAGLOCK", "SERIALIZABLE", "READPAST", "FORCESEEK", "FORCESCAN", "NOEXPAND" })
            {
                var ex = Assert.ThrowsAny<Exception>(
                    () => db.ExecuteQuery($"SELECT [id] FROM [Orders] WITH ({hint})"));
                Assert.Contains(hint, ex.Message, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("T-SQL profile", ex.Message, StringComparison.Ordinal);
            }

            // An unknown hint is refused the same way rather than ignored.
            var unknown = Assert.ThrowsAny<Exception>(
                () => db.ExecuteQuery("SELECT [id] FROM [Orders] WITH (BOGUS)"));
            Assert.Contains("BOGUS", unknown.Message, StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IndexHint_IsValidatedAgainstTheTablesIndexes(bool singleFile)
    {
        Run(singleFile, db =>
        {
            db.ExecuteSQL("CREATE TABLE [Orders] ([id] INT PRIMARY KEY, [v] TEXT)");
            db.ExecuteSQL("INSERT INTO [Orders] ([id], [v]) VALUES (1, 'a'), (2, 'b')");
            db.ExecuteSQL("CREATE INDEX [IX_Orders_v] ON [Orders] ([v])");

            Assert.Equal(2, db.ExecuteQuery("SELECT [id] FROM [Orders] WITH (INDEX([IX_Orders_v]))").Count);

            var ex = Assert.ThrowsAny<Exception>(
                () => db.ExecuteQuery("SELECT [id] FROM [Orders] WITH (INDEX([nope]))"));
            Assert.Contains("Index 'nope' on table", ex.Message, StringComparison.Ordinal);
            Assert.Contains("does not exist", ex.Message, StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OptionHints_AllowListAndRefusal(bool singleFile)
    {
        Run(singleFile, db =>
        {
            db.ExecuteSQL("CREATE TABLE [Orders] ([id] INT PRIMARY KEY, [v] TEXT)");
            db.ExecuteSQL("INSERT INTO [Orders] ([id], [v]) VALUES (1, 'a'), (2, 'b')");

            Assert.Equal(2, db.ExecuteQuery("SELECT [id] FROM [Orders] OPTION (RECOMPILE)").Count);
            Assert.Equal(2, db.ExecuteQuery("SELECT [id] FROM [Orders] OPTION (MAXDOP 1)").Count);
            Assert.Equal(2, db.ExecuteQuery("SELECT [id] FROM [Orders] OPTION (RECOMPILE, HASH JOIN, FORCE ORDER, KEEP PLAN)").Count);
            Assert.Equal(2, db.ExecuteQuery("SELECT [id] FROM [Orders] OPTION (OPTIMIZE FOR UNKNOWN)").Count);

            var ex = Assert.ThrowsAny<Exception>(
                () => db.ExecuteQuery("SELECT [id] FROM [Orders] OPTION (BOGUS)"));
            Assert.Contains("BOGUS", ex.Message, StringComparison.Ordinal);
            Assert.Contains("T-SQL profile", ex.Message, StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HintsInsideALiteral_AreNotStripped(bool singleFile)
    {
        Run(singleFile, db =>
        {
            db.ExecuteSQL("CREATE TABLE [Orders] ([id] INT PRIMARY KEY, [v] TEXT)");
            db.ExecuteSQL("INSERT INTO [Orders] ([id], [v]) VALUES (1, 'WITH (NOLOCK)')");

            Assert.Equal(
                ["WITH (NOLOCK)"],
                Text(db.ExecuteQuery("SELECT [v] FROM [Orders] WHERE [v] = 'WITH (NOLOCK)'"), "v"));
        });
    }

    [Fact]
    public void Rewrite_StripsHintsAndKeepsQuotedText()
    {
        Assert.Equal(
            "SELECT [id] FROM [Orders] WHERE [v] = 'b'",
            SharpCoreDB.Services.TsqlTableHints.Rewrite(
                "SELECT [id] FROM [Orders] WITH (NOLOCK) WHERE [v] = 'b'", static _ => null));
        Assert.Equal(
            "SELECT [id] FROM [Orders] WHERE [v] = 'WITH (NOLOCK)'",
            SharpCoreDB.Services.TsqlTableHints.Rewrite(
                "SELECT [id] FROM [Orders] WHERE [v] = 'WITH (NOLOCK)'", static _ => null));
    }

    private static void Run(bool singleFile, Action<IDatabase> body)
    {
        using var host = new DialectProfileTestHost("SCDB_TsqlHints", "tsqlhints");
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
