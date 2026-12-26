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
/// <c>COL_NAME</c> turn a <c>sys.*</c> id back into the name — the join a T-SQL client needs. Every case runs on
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
                "id|1|1|CLUSTERED|1|1|0",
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

    private static string Text(object? value) => DialectProfileTestHost.Text(value);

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
