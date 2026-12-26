// <copyright file="TsqlKeyConstraintSyntaxTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Linq;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// The T-SQL spelling of a key constraint (issue #939): <c>CONSTRAINT [PK_Users] PRIMARY KEY CLUSTERED ([Id] ASC)
/// WITH (PAD_INDEX = OFF, …) ON [PRIMARY]</c> and <c>UNIQUE NONCLUSTERED ([Email] ASC)</c> — the index layout keyword,
/// the per-column <c>ASC</c> / <c>DESC</c> and the storage clauses after the list, as SSMS and the SQL Server EF Core
/// provider write them. The key the statement declares must be the key the table enforces and reports, on directory
/// and single-file storage alike.
/// </summary>
public sealed class TsqlKeyConstraintSyntaxTests
{
    private const string SsmsStorage = "WITH (PAD_INDEX = OFF, STATISTICS_NORECOMPUTE = OFF, IGNORE_DUP_KEY = OFF, " +
        "ALLOW_ROW_LOCKS = ON, ALLOW_PAGE_LOCKS = ON) ON [PRIMARY]";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreateTable_SsmsShapedKeyConstraints_AreEnforcedAndReported(bool singleFile)
    {
        Run(singleFile, db =>
        {
            db.ExecuteSQL(
                "CREATE TABLE [Users] ([Id] INT IDENTITY(1,1) NOT NULL, [Email] NVARCHAR(256) NOT NULL, " +
                $"CONSTRAINT [PK_Users] PRIMARY KEY CLUSTERED ([Id] ASC) {SsmsStorage}, " +
                $"CONSTRAINT [UQ_Users_Email] UNIQUE NONCLUSTERED ([Email] ASC) {SsmsStorage}) ON [PRIMARY]");

            db.ExecuteSQL("INSERT INTO [Users] ([Email]) VALUES ('a@x')");

            // The clustered primary key is a key: a second row cannot take the same Id.
            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("INSERT INTO [Users] ([Id], [Email]) VALUES (1, 'b@x')"));

            // The nonclustered unique constraint is enforced.
            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("INSERT INTO [Users] ([Email]) VALUES ('a@x')"));

            var constraints = ((IMetadataProvider)db).GetConstraints("Users");
            var primaryKey = Assert.Single(constraints, c => c.Kind == ConstraintKind.PrimaryKey);
            Assert.Equal("PK_Users", primaryKey.Name);
            Assert.True(primaryKey.IsDeclaredName);
            Assert.Equal(["Id"], primaryKey.Columns);

            var unique = Assert.Single(constraints, c => c.Kind == ConstraintKind.Unique);
            Assert.Equal("UQ_Users_Email", unique.Name);
            Assert.True(unique.IsDeclaredName);
            Assert.Equal(["Email"], unique.Columns);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreateTable_ColumnLevelLayoutKeywords_KeepKeyAndUnique(bool singleFile)
    {
        Run(singleFile, db =>
        {
            db.ExecuteSQL(
                "CREATE TABLE [Items] ([Id] INT NOT NULL PRIMARY KEY CLUSTERED, " +
                "[Code] NVARCHAR(20) NOT NULL UNIQUE NONCLUSTERED) ON [PRIMARY]");

            db.ExecuteSQL("INSERT INTO [Items] ([Id], [Code]) VALUES (1, 'a')");
            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("INSERT INTO [Items] ([Id], [Code]) VALUES (1, 'b')"));
            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("INSERT INTO [Items] ([Id], [Code]) VALUES (2, 'a')"));

            var constraints = ((IMetadataProvider)db).GetConstraints("Items");
            Assert.Equal(["Id"], Assert.Single(constraints, c => c.Kind == ConstraintKind.PrimaryKey).Columns);
            Assert.Equal(["Code"], Assert.Single(constraints, c => c.Kind == ConstraintKind.Unique).Columns);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreateTable_CompositeKeyWithSortDirections_ReadsEveryKeyColumn(bool singleFile)
    {
        Run(singleFile, db =>
        {
            db.ExecuteSQL(
                "CREATE TABLE [Pairs] ([Tenant] INT NOT NULL, [Seq] INT NOT NULL, " +
                $"CONSTRAINT [PK_Pairs] PRIMARY KEY CLUSTERED ([Tenant] ASC, [Seq] DESC) {SsmsStorage}) ON [PRIMARY]");

            db.ExecuteSQL("INSERT INTO [Pairs] ([Tenant], [Seq]) VALUES (1, 1)");
            db.ExecuteSQL("INSERT INTO [Pairs] ([Tenant], [Seq]) VALUES (1, 2)");
            db.ExecuteSQL("INSERT INTO [Pairs] ([Tenant], [Seq]) VALUES (2, 1)");
            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("INSERT INTO [Pairs] ([Tenant], [Seq]) VALUES (1, 1)"));

            var constraints = ((IMetadataProvider)db).GetConstraints("Pairs");
            var primaryKey = Assert.Single(constraints, c => c.Kind == ConstraintKind.PrimaryKey);
            Assert.Equal("PK_Pairs", primaryKey.Name);
            Assert.Equal(["Tenant", "Seq"], primaryKey.Columns);
            Assert.Equal(3, db.ExecuteQuery("SELECT [Seq] FROM [Pairs]").Count);

            // The stored DDL is accepted again: drop and recreate from it.
            var script = ((IMetadataProvider)db).GetCreateTableScript("Pairs");
            Assert.NotNull(script);
            db.ExecuteSQL("DROP TABLE [Pairs]");
            db.ExecuteSQL(script!);
            db.ExecuteSQL("INSERT INTO [Pairs] ([Tenant], [Seq]) VALUES (1, 1)");
            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("INSERT INTO [Pairs] ([Tenant], [Seq]) VALUES (1, 1)"));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreateTable_UnnamedKeysWithLayoutKeywords_StayAnUnnamedKey(bool singleFile)
    {
        Run(singleFile, db =>
        {
            db.ExecuteSQL(
                "CREATE TABLE [Notes] ([Id] INT NOT NULL, [Slug] NVARCHAR(40) NOT NULL, " +
                $"PRIMARY KEY CLUSTERED ([Id] ASC) {SsmsStorage}, UNIQUE NONCLUSTERED ([Slug] ASC)) ON [PRIMARY]");

            db.ExecuteSQL("INSERT INTO [Notes] ([Id], [Slug]) VALUES (1, 'a')");
            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("INSERT INTO [Notes] ([Id], [Slug]) VALUES (1, 'b')"));
            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("INSERT INTO [Notes] ([Id], [Slug]) VALUES (2, 'a')"));

            // Neither machine word became a column, and the key columns are the declared ones.
            var columns = ((IMetadataProvider)db).GetColumns("Notes").Select(c => c.Name).ToArray();
            Assert.Equal(["Id", "Slug"], columns);
            var constraints = ((IMetadataProvider)db).GetConstraints("Notes");
            Assert.Equal(["Id"], Assert.Single(constraints, c => c.Kind == ConstraintKind.PrimaryKey).Columns);
            Assert.Equal(["Slug"], Assert.Single(constraints, c => c.Kind == ConstraintKind.Unique).Columns);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AlterTableAddKeyConstraints_WithLayoutKeywords_AreEnforcedAndNamed(bool singleFile)
    {
        Run(singleFile, db =>
        {
            db.ExecuteSQL("CREATE TABLE [Orders] ([Id] INT NOT NULL, [Code] NVARCHAR(20) NOT NULL)");
            db.ExecuteSQL("INSERT INTO [Orders] ([Id], [Code]) VALUES (1, 'a')");

            db.ExecuteSQL(
                $"ALTER TABLE [Orders] ADD CONSTRAINT [PK_Orders] PRIMARY KEY CLUSTERED ([Id] ASC) {SsmsStorage}");
            db.ExecuteSQL(
                $"ALTER TABLE [Orders] ADD CONSTRAINT [UQ_Orders_Code] UNIQUE NONCLUSTERED ([Code] ASC) {SsmsStorage}");

            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("INSERT INTO [Orders] ([Id], [Code]) VALUES (1, 'b')"));
            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("INSERT INTO [Orders] ([Id], [Code]) VALUES (2, 'a')"));

            // A table has one primary key: a second one is still refused.
            Assert.ThrowsAny<Exception>(() =>
                db.ExecuteSQL($"ALTER TABLE [Orders] ADD CONSTRAINT [PK_Orders2] PRIMARY KEY CLUSTERED ([Code] ASC) {SsmsStorage}"));

            var constraints = ((IMetadataProvider)db).GetConstraints("Orders");
            var primaryKey = Assert.Single(constraints, c => c.Kind == ConstraintKind.PrimaryKey);
            Assert.Equal("PK_Orders", primaryKey.Name);
            Assert.True(primaryKey.IsDeclaredName);
            Assert.Equal(["Id"], primaryKey.Columns);

            var unique = Assert.Single(constraints, c => c.Kind == ConstraintKind.Unique);
            Assert.Equal("UQ_Orders_Code", unique.Name);
            Assert.Equal(["Code"], unique.Columns);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AlterTableAddCompositeUnique_WithSortDirections_ReadsEveryKeyColumn(bool singleFile)
    {
        Run(singleFile, db =>
        {
            db.ExecuteSQL("CREATE TABLE [Pairs] ([Tenant] INT NOT NULL, [Seq] INT NOT NULL)");
            db.ExecuteSQL("INSERT INTO [Pairs] ([Tenant], [Seq]) VALUES (1, 1)");

            db.ExecuteSQL(
                "ALTER TABLE [Pairs] ADD CONSTRAINT [UQ_Pairs] UNIQUE NONCLUSTERED ([Tenant] ASC, [Seq] DESC)");

            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("INSERT INTO [Pairs] ([Tenant], [Seq]) VALUES (1, 1)"));
            db.ExecuteSQL("INSERT INTO [Pairs] ([Tenant], [Seq]) VALUES (1, 2)");

            var unique = Assert.Single(((IMetadataProvider)db).GetConstraints("Pairs"), c => c.Kind == ConstraintKind.Unique);
            Assert.Equal("UQ_Pairs", unique.Name);
            Assert.Equal(["Tenant", "Seq"], unique.Columns);
        });
    }

    private static void Run(bool singleFile, Action<IDatabase> body)
    {
        using var host = new DialectProfileTestHost("SCDB_TsqlKeySyntax", "keysyntax");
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
}
