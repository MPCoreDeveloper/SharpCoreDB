// <copyright file="TsqlIndexCatalogTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Linq;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// <c>sys.indexes</c> in SQL Server's shape (issue #937): the primary key's index has a row (<c>index_id</c> 1,
/// <c>type_desc</c> <c>CLUSTERED</c>, <c>is_primary_key</c> 1), declared indexes follow from <c>index_id</c> 2 with
/// <c>NONCLUSTERED</c>, a table without a primary key gets the <c>HEAP</c> row, and <c>OBJECT_NAME</c> /
/// <c>COL_NAME</c> turn a <c>sys.*</c> id back into the name â€” the join a T-SQL client needs. Every case runs on
/// directory and single-file storage.
/// </summary>
public sealed class TsqlIndexCatalogTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SysIndexes_ReportsThePrimaryKeyRowAndDeclaredIndexes(bool singleFile)
    {
        Run(singleFile, db =>
        {
            db.ExecuteSQL("CREATE TABLE [t] ([id] INTEGER IDENTITY(1,1) PRIMARY KEY, [name] TEXT, [code] TEXT)");
            db.ExecuteSQL("CREATE UNIQUE INDEX ix_t_code ON [t] ([code])");
            db.ExecuteSQL("CREATE INDEX ix_t_name ON [t] ([name])");

            var rows = db.ExecuteQuery(
                "SELECT name, index_id, type, type_desc, is_unique, is_primary_key, is_unique_constraint " +
                "FROM sys.indexes WHERE object_id = OBJECT_ID('t') ORDER BY index_id")
                .Select(static row => string.Join("|", new[]
                {
                    Text(row["name"]), Text(row["index_id"]), Text(row["type"]), Text(row["type_desc"]),
                    Text(row["is_unique"]), Text(row["is_primary_key"]), Text(row["is_unique_constraint"]),
                }));

            Assert.Equal(
            [
                "t_pkey|1|1|CLUSTERED|1|1|0",
                "ix_t_code|2|2|NONCLUSTERED|1|0|0",
                "ix_t_name|3|2|NONCLUSTERED|0|0|0",
            ], rows);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SysIndexes_KeylessTable_ReportsTheHeapRow(bool singleFile)
    {
        Run(singleFile, db =>
        {
            db.ExecuteSQL("CREATE TABLE [h] ([a] INT, [b] TEXT)");

            var row = Assert.Single(db.ExecuteQuery(
                "SELECT name, index_id, type, type_desc, is_primary_key FROM sys.indexes WHERE object_id = OBJECT_ID('h')"));
            Assert.True(
                row["name"] is null or DBNull,
                $"the heap row has no name: '{Text(row["name"])}' ({row["name"]?.GetType().Name})");
            Assert.Equal("0", Text(row["index_id"]));
            Assert.Equal("0", Text(row["type"]));
            Assert.Equal("HEAP", Text(row["type_desc"]));
            Assert.Equal("0", Text(row["is_primary_key"]));

            // A declared index does not make the table non-heap: it keeps its heap row, and a nonclustered index is
            // numbered from 2 (index_id 1 is the clustered index, which a heap does not have).
            db.ExecuteSQL("CREATE INDEX ix_h_a ON [h] ([a])");
            Assert.Equal(
                ["<null>|0", "ix_h_a|2"],
                db.ExecuteQuery(
                    "SELECT name, index_id FROM sys.indexes WHERE object_id = OBJECT_ID('h') ORDER BY index_id")
                    .Select(static r => $"{(r["name"] is null or DBNull ? "<null>" : Text(r["name"]))}|{Text(r["index_id"])}"));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ObjectNameAndColName_AreTheInverseOfObjectId(bool singleFile)
    {
        Run(singleFile, db =>
        {
            db.ExecuteSQL("CREATE TABLE [t] ([id] INTEGER PRIMARY KEY, [name] TEXT, [code] TEXT)");

            var row = db.ExecuteQuery(
                "SELECT OBJECT_NAME(OBJECT_ID('t')) AS n, COL_NAME(OBJECT_ID('t'), 1) AS c1, " +
                "COL_NAME(OBJECT_ID('t'), 2) AS c2, COL_NAME(OBJECT_ID('t'), 99) AS missing, " +
                "OBJECT_NAME(999) AS nobody").Single();

            Assert.Equal("t", Text(row["n"]));
            Assert.Equal("id", Text(row["c1"]));
            Assert.Equal("name", Text(row["c2"]));
            Assert.True(row["missing"] is null or DBNull);
            Assert.True(row["nobody"] is null or DBNull);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SysIndexColumns_ListsKeyColumnsThenTheIncludedOnes(bool singleFile)
    {
        Run(singleFile, db =>
        {
            db.ExecuteSQL("CREATE TABLE [t] ([id] INTEGER PRIMARY KEY, [name] TEXT, [code] TEXT, [note] TEXT)");
            db.ExecuteSQL("CREATE INDEX ix_t_name ON [t] ([name]) INCLUDE ([code])");

            // The acceptance shape: the view joined back to sys.columns for the names.
            Assert.Equal(
                ["name|1|0|2|1", "code|0|1|3|2"],
                db.ExecuteQuery(
                    "SELECT c.name, ic.key_ordinal, ic.is_included_column, ic.column_id, ic.index_column_id " +
                    "FROM sys.index_columns ic JOIN sys.columns c " +
                    "ON c.object_id = ic.object_id AND c.column_id = ic.column_id " +
                    "WHERE ic.object_id = OBJECT_ID('t') AND ic.index_id = 2 ORDER BY ic.index_column_id")
                    .Select(static r => string.Join("|", new[]
                    {
                        Text(r["name"]), Text(r["key_ordinal"]), Text(r["is_included_column"]),
                        Text(r["column_id"]), Text(r["index_column_id"]),
                    })));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SysIndexColumns_PrimaryKeyRow_ListsTheKeyColumnsInKeyOrder(bool singleFile)
    {
        Run(singleFile, db =>
        {
            db.ExecuteSQL("CREATE TABLE [t] ([id] INTEGER PRIMARY KEY, [name] TEXT)");
            db.ExecuteSQL(
                "CREATE TABLE [p] ([tenant] INTEGER NOT NULL, [seq] INTEGER NOT NULL, " +
                "CONSTRAINT [PK_p] PRIMARY KEY CLUSTERED ([tenant] ASC, [seq] DESC))");

            Assert.Equal(
                ["1|1|1", "1|2|2"],
                db.ExecuteQuery(
                    "SELECT index_id, key_ordinal, column_id FROM sys.index_columns " +
                    "WHERE object_id = OBJECT_ID('p') ORDER BY index_column_id")
                    .Select(static r => $"{Text(r["index_id"])}|{Text(r["key_ordinal"])}|{Text(r["column_id"])}"));

            Assert.Equal(
                ["1|1|0"],
                db.ExecuteQuery(
                    "SELECT index_id, key_ordinal, is_included_column FROM sys.index_columns " +
                    "WHERE object_id = OBJECT_ID('t') ORDER BY index_column_id")
                    .Select(static r => $"{Text(r["index_id"])}|{Text(r["key_ordinal"])}|{Text(r["is_included_column"])}"));
        });
    }

    private static string Text(object? value) => DialectProfileTestHost.Text(value);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SysKeyConstraints_ListsTheDeclaredAndTheUnnamedKeyNames(bool singleFile)
    {
        Run(singleFile, db =>
        {
            db.ExecuteSQL(
                "CREATE TABLE [k] ([id] INTEGER NOT NULL, [code] TEXT NOT NULL, " +
                "CONSTRAINT [PK_k] PRIMARY KEY CLUSTERED ([id] ASC), CONSTRAINT [UQ_k_code] UNIQUE ([code]))");
            db.ExecuteSQL("CREATE TABLE [u] ([id] INTEGER PRIMARY KEY, [v] TEXT)");

            Assert.Equal(
                ["PK_k|PK|1|0", "UQ_k_code|UQ|<null>|0"],
                db.ExecuteQuery(
                    "SELECT name, type, unique_index_id, is_system_named FROM sys.key_constraints " +
                    "WHERE parent_object_id = OBJECT_ID('k') ORDER BY name")
                    .Select(static r => $"{Text(r["name"])}|{Text(r["type"])}|" +
                        $"{(r["unique_index_id"] is null or DBNull ? "<null>" : Text(r["unique_index_id"]))}|" +
                        $"{Text(r["is_system_named"])}"));

            // An unnamed primary key is reported under the profile's deterministic name.
            Assert.Equal(
                ["u_pkey|PK|PRIMARY_KEY_CONSTRAINT|1|1"],
                db.ExecuteQuery(
                    "SELECT name, type, type_desc, unique_index_id, is_system_named FROM sys.key_constraints " +
                    "WHERE parent_object_id = OBJECT_ID('u')")
                    .Select(static r => string.Join("|", new[]
                    {
                        Text(r["name"]), Text(r["type"]), Text(r["type_desc"]),
                        Text(r["unique_index_id"]), Text(r["is_system_named"]),
                    })));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SpHelpindex_DescribesTheTablesIndexes(bool singleFile)
    {
        Run(singleFile, db =>
        {
            db.ExecuteSQL("CREATE TABLE [t] ([id] INTEGER PRIMARY KEY, [name] TEXT, [code] TEXT)");
            db.ExecuteSQL("CREATE UNIQUE INDEX ix_t_code ON [t] ([code])");
            db.ExecuteSQL("CREATE INDEX ix_t_name ON [t] ([name])");

            Assert.Equal(
            [
                "t_pkey|clustered, unique, primary key located on PRIMARY|id",
                "ix_t_code|nonclustered, unique located on PRIMARY|code",
                "ix_t_name|nonclustered located on PRIMARY|name",
            ],
            db.ExecuteQuery("EXEC sp_helpindex 't'")
                .Select(static r => $"{Text(r["index_name"])}|{Text(r["index_description"])}|{Text(r["index_keys"])}"));

            // The other EXEC spellings name the same procedure.
            Assert.Equal(3, db.ExecuteQuery("EXECUTE dbo.sp_helpindex N't'").Count);

            // A heap has no index to describe.
            db.ExecuteSQL("CREATE TABLE [h] ([a] INT)");
            Assert.Empty(db.ExecuteQuery("EXEC sp_helpindex 'h'"));

            // A table the database does not have is refused, in SQL Server's words.
            var ex = Assert.ThrowsAny<Exception>(() => db.ExecuteQuery("EXEC sp_helpindex 'missing'"));
            Assert.Contains("does not exist in database", ex.Message, StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SysIndexCatalog_SurvivesAReopen(bool singleFile)
    {
        using var host = new DialectProfileTestHost("SCDB_TsqlIndexCatalogReopen", "indexcatalogreopen");
        var db = host.Open(SqlDialectKind.TSql, singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE [t] ([id] INTEGER PRIMARY KEY, [name] TEXT)");
            db.ExecuteSQL("CREATE INDEX ix_t_name ON [t] ([name])");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        var reopened = host.Open(SqlDialectKind.TSql, singleFile);
        try
        {
            Assert.Equal(
                ["t_pkey|1|CLUSTERED|1", "ix_t_name|2|NONCLUSTERED|0"],
                reopened.ExecuteQuery(
                    "SELECT name, index_id, type_desc, is_primary_key FROM sys.indexes " +
                    "WHERE object_id = OBJECT_ID('t') ORDER BY index_id")
                    .Select(static r => string.Join("|", new[]
                    {
                        Text(r["name"]), Text(r["index_id"]), Text(r["type_desc"]), Text(r["is_primary_key"]),
                    })));
            Assert.Equal(
                ["name|1|0"],
                reopened.ExecuteQuery(
                    "SELECT c.name, ic.key_ordinal, ic.is_included_column FROM sys.index_columns ic " +
                    "JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id " +
                    "WHERE ic.object_id = OBJECT_ID('t') AND ic.index_id = 2")
                    .Select(static r => $"{Text(r["name"])}|{Text(r["key_ordinal"])}|{Text(r["is_included_column"])}"));
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    private static void Run(bool singleFile, Action<IDatabase> body)
    {
        using var host = new DialectProfileTestHost("SCDB_TsqlIndexCatalog", "indexcatalog");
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
