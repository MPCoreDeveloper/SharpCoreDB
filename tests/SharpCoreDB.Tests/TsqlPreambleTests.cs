// <copyright file="TsqlPreambleTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Linq;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// The T-SQL script preamble (spec 013 FR-8, issue #940): the <c>SET</c> options and <c>USE</c> that open nearly every
/// T-SQL script. Each option is either accepted as a documented no-op or refused with a message naming the option and
/// the profile; <c>SET TRANSACTION ISOLATION LEVEL …</c> and <c>SET @var = …</c> keep their own paths, and the other
/// profiles are not touched.
/// </summary>
public sealed class TsqlPreambleTests
{
    private const string Profile = "T-SQL profile";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NoOpOptions_AreAccepted_AndTheScriptRuns(bool singleFile)
    {
        Run(singleFile, db =>
        {
            foreach (var statement in new[]
            {
                "SET ANSI_NULLS ON", "SET QUOTED_IDENTIFIER ON", "SET NOCOUNT ON",
                "SET ANSI_PADDING ON", "SET ANSI_WARNINGS ON", "SET ARITHABORT ON",
                "SET CONCAT_NULL_YIELDS_NULL ON", "SET NUMERIC_ROUNDABORT ON",
                "SET XACT_ABORT ON", "SET STATISTICS IO ON", "SET STATISTICS TIME OFF",
                "SET DATEFORMAT ymd", "SET NOCOUNT OFF", "SET XACT_ABORT OFF",
            })
            {
                db.ExecuteSQL(statement);
            }

            Assert.Equal(["1"], Text(db.ExecuteQuery("SELECT 1 AS v"), "v"));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RefusedOptions_NameTheOptionAndTheProfile(bool singleFile)
    {
        Run(singleFile, db =>
        {
            foreach (var (statement, option) in new[]
            {
                ("SET ANSI_NULLS OFF", "ANSI_NULLS"),
                ("SET QUOTED_IDENTIFIER OFF", "QUOTED_IDENTIFIER"),
                ("SET ANSI_PADDING OFF", "ANSI_PADDING"),
                ("SET ANSI_WARNINGS OFF", "ANSI_WARNINGS"),
                ("SET ARITHABORT OFF", "ARITHABORT"),
                ("SET CONCAT_NULL_YIELDS_NULL OFF", "CONCAT_NULL_YIELDS_NULL"),
                ("SET NUMERIC_ROUNDABORT OFF", "NUMERIC_ROUNDABORT"),
                ("SET DATEFORMAT mdy", "DATEFORMAT"),
                ("SET ROWCOUNT 10", "ROWCOUNT"),
                ("SET STATISTICS XML ON", "STATISTICS"),
            })
            {
                var ex = Assert.ThrowsAny<Exception>(() => db.ExecuteSQL(statement));
                Assert.Contains(option, ex.Message, StringComparison.OrdinalIgnoreCase);
                Assert.Contains(Profile, ex.Message, StringComparison.Ordinal);
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Use_CurrentDatabaseIsAccepted_AnyOtherIsRefused(bool singleFile)
    {
        Run(singleFile, db =>
        {
            var current = Text(db.ExecuteQuery("SELECT DB_NAME() AS name"), "name")[0];

            db.ExecuteSQL($"USE [{current}]");

            var ex = Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("USE [other_db]"));
            Assert.Contains("other_db", ex.Message, StringComparison.Ordinal);
            Assert.Contains("does not exist", ex.Message, StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SetIdentityInsert_TurnsOnAndOff_BySqlServersRules(bool singleFile)
    {
        Run(singleFile, db =>
        {
            db.ExecuteSQL("CREATE TABLE [Statuses] ([Id] INT IDENTITY(1,1) PRIMARY KEY, [Name] TEXT)");
            db.ExecuteSQL("CREATE TABLE [Others] ([Id] INT IDENTITY(1,1) PRIMARY KEY, [Name] TEXT)");
            db.ExecuteSQL("CREATE TABLE [Plain] ([Id] INT PRIMARY KEY, [Name] TEXT)");

            // OFF with nothing ON is accepted, as SQL Server accepts it.
            db.ExecuteSQL("SET IDENTITY_INSERT [Statuses] OFF");

            // ON for a table with an identity column — bare and schema-qualified spellings.
            db.ExecuteSQL("SET IDENTITY_INSERT [Statuses] ON");
            db.ExecuteSQL("SET IDENTITY_INSERT [Statuses] ON"); // idempotent for the same table
            db.ExecuteSQL("SET IDENTITY_INSERT [Statuses] OFF");
            db.ExecuteSQL("SET IDENTITY_INSERT [dbo].[Statuses] ON");

            // One table at a time: a second ON for another table is refused, with SQL Server's wording.
            var busy = Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("SET IDENTITY_INSERT [Others] ON"));
            Assert.Contains("IDENTITY_INSERT is already ON for table 'Statuses'", busy.Message, StringComparison.Ordinal);
            Assert.Contains("Cannot perform SET operation for table 'Others'", busy.Message, StringComparison.Ordinal);

            // The active table is released by its own OFF; then the other table can be turned on.
            db.ExecuteSQL("SET IDENTITY_INSERT [Statuses] OFF");
            db.ExecuteSQL("SET IDENTITY_INSERT [Others] ON");
            db.ExecuteSQL("SET IDENTITY_INSERT [Others] OFF");

            // A table without an identity column, and a table that does not exist, are refused.
            var noIdentity = Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("SET IDENTITY_INSERT [Plain] ON"));
            Assert.Contains("does not have an identity column", noIdentity.Message, StringComparison.Ordinal);
            var missing = Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("SET IDENTITY_INSERT [Missing] ON"));
            Assert.Contains("does not exist", missing.Message, StringComparison.Ordinal);

            // Malformed statements are refused by name.
            var malformed = Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("SET IDENTITY_INSERT [Statuses] MAYBE"));
            Assert.Contains("IDENTITY_INSERT", malformed.Message, StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SetIdentityInsert_IsPerSession(bool singleFile)
    {
        Run(singleFile, db =>
        {
            db.ExecuteSQL("CREATE TABLE [Statuses] ([Id] INT IDENTITY(1,1) PRIMARY KEY, [Name] TEXT)");

            using (SharpCoreDB.Services.DialectContext.Push(SqlDialectKind.TSql, "identity-session-a"))
            {
                db.ExecuteSQL("SET IDENTITY_INSERT [Statuses] ON");
            }

            // Another session does not see the flag: it can turn the same table on, and OFF is a no-op there.
            using (SharpCoreDB.Services.DialectContext.Push(SqlDialectKind.TSql, "identity-session-b"))
            {
                db.ExecuteSQL("SET IDENTITY_INSERT [Statuses] OFF");
                db.ExecuteSQL("SET IDENTITY_INSERT [Statuses] ON");
                db.ExecuteSQL("SET IDENTITY_INSERT [Statuses] OFF");
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IdentityInsert_ExplicitValueIsRefusedUntilOn_AndTheCounterFollows(bool singleFile)
    {
        Run(singleFile, db =>
        {
            db.ExecuteSQL("CREATE TABLE [Statuses] ([Id] INT IDENTITY(1,1) PRIMARY KEY, [Name] TEXT)");

            // IDENTITY_INSERT OFF: an explicit value for the identity column is refused (SQL Server Msg 544).
            var refused = Assert.ThrowsAny<Exception>(
                () => db.ExecuteSQL("INSERT INTO [Statuses] ([Id], [Name]) VALUES (0, 'New')"));
            Assert.Contains(
                "Cannot insert explicit value for identity column in table 'Statuses' when IDENTITY_INSERT is set to OFF.",
                refused.Message,
                StringComparison.Ordinal);
            Assert.Equal([], Text(db.ExecuteQuery("SELECT [Id] FROM [Statuses]"), "Id"));

            // ON: the explicit value is stored.
            db.ExecuteSQL("SET IDENTITY_INSERT [Statuses] ON");
            db.ExecuteSQL("INSERT INTO [Statuses] ([Id], [Name]) VALUES (10, 'New')");

            // With the flag ON the statement must name its columns (SQL Server Msg 8101).
            var needsList = Assert.ThrowsAny<Exception>(
                () => db.ExecuteSQL("INSERT INTO [Statuses] VALUES (11, 'Active')"));
            Assert.Contains(
                "can only be specified when a column list is used and IDENTITY_INSERT is ON.",
                needsList.Message,
                StringComparison.Ordinal);

            // The INSERT … SELECT path is held to the same rules, and its explicit value is stored too.
            db.ExecuteSQL("INSERT INTO [Statuses] ([Id], [Name]) SELECT [Id] + 100, 'Copy' FROM [Statuses] WHERE [Id] = 10");
            db.ExecuteSQL("SET IDENTITY_INSERT [Statuses] OFF");

            Assert.Equal(["10", "110"], Text(db.ExecuteQuery("SELECT [Id] FROM [Statuses] ORDER BY [Id]"), "Id"));

            // The counter continues past the highest value written: the next implicit insert is 111, not 1.
            db.ExecuteSQL("INSERT INTO [Statuses] ([Name]) VALUES ('Active')");
            Assert.Equal(["111"], Text(db.ExecuteQuery("SELECT [Id] FROM [Statuses] WHERE [Name] = 'Active'"), "Id"));

            // …and an explicit value above the counter moves it again.
            db.ExecuteSQL("SET IDENTITY_INSERT [Statuses] ON");
            db.ExecuteSQL("INSERT INTO [Statuses] ([Id], [Name]) VALUES (500, 'Archived')");
            db.ExecuteSQL("SET IDENTITY_INSERT [Statuses] OFF");
            db.ExecuteSQL("INSERT INTO [Statuses] ([Name]) VALUES ('Closed')");
            Assert.Equal(["501"], Text(db.ExecuteQuery("SELECT [Id] FROM [Statuses] WHERE [Name] = 'Closed'"), "Id"));

            // OFF again: the refusal is back.
            var again = Assert.ThrowsAny<Exception>(
                () => db.ExecuteSQL("INSERT INTO [Statuses] ([Id], [Name]) VALUES (7, 'Nope')"));
            Assert.Contains("IDENTITY_INSERT is set to OFF.", again.Message, StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IdentityInsert_OtherProfilesKeepWritingExplicitKeys(bool singleFile)
    {
        // The flag and its refusals belong to the T-SQL profile; Sqlite and Native keep storing explicit keys.
        Run(singleFile, db =>
        {
            db.ExecuteSQL("CREATE TABLE ids (id INTEGER PRIMARY KEY, name TEXT)");
            db.ExecuteSQL("INSERT INTO ids (id, name) VALUES (42, 'a')");
            Assert.Equal(["42"], Text(db.ExecuteQuery("SELECT id FROM ids"), "id"));
        }, SqlDialectKind.Sqlite);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SetTransactionIsolation_StillWorks_UnderTsql(bool singleFile)
    {
        Run(singleFile, db => db.ExecuteSQL("SET TRANSACTION ISOLATION LEVEL READ COMMITTED"));
    }

    [Fact]
    public void NativeProfile_DoesNotAcceptThePreamble()
    {
        using var host = new DialectProfileTestHost("SCDB_PreambleNative", "preamblenative");
        var db = host.Open(SqlDialectKind.Native, singleFile: false);
        try
        {
            var ex = Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("SET NOCOUNT ON"));
            Assert.Contains("Unsupported SQL statement", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static string[] Text(System.Collections.Generic.IEnumerable<System.Collections.Generic.Dictionary<string, object>> rows, string column) =>
        [.. System.Linq.Enumerable.Select(rows, row => Convert.ToString(row[column], System.Globalization.CultureInfo.InvariantCulture) ?? "NULL")];

    private static void Run(bool singleFile, Action<IDatabase> body, SqlDialectKind dialect = SqlDialectKind.TSql)
    {
        using var host = new DialectProfileTestHost("SCDB_Preamble", "preamble");
        var db = host.Open(dialect, singleFile);
        try
        {
            body(db);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }
}
