// <copyright file="IndexUsageAndRedundancyTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Schema;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Index usage statistics and the redundancy report (issue #933): <c>information_schema.index_usage</c>,
/// <c>information_schema.index_redundancy</c>, <c>PRAGMA index_usage</c>, and the <c>is_primary</c> correction that
/// makes a user index on the key column report <c>NO</c>.
/// </summary>
public sealed class IndexUsageAndRedundancyTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_IndexUsage_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    public IndexUsageAndRedundancyTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public static TheoryData<string> Modes => new() { "directory", "page-based", "single-file" };

    public void Dispose()
    {
        foreach (var db in _opened)
        {
            try
            {
                (db as IDisposable)?.Dispose();
            }
            catch (Exception)
            {
                // A database that is already closed is not a test failure.
            }
        }

        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of a temp directory.
        }
    }

    [Fact]
    public void PointLookup_MovesTheSeeksOfTheUsedIndex_AndLeavesAnUnusedIndexAtZero()
    {
        var db = Open("directory", Path.Combine(_root, "seeks"));
        CreateNotes(db);
        db.ExecuteSQL("CREATE INDEX ix_notes_body ON notes (body)");
        db.ExecuteSQL("CREATE INDEX ix_notes_class1 ON notes (classification1)");

        var rows = db.ExecuteQuery("SELECT id FROM notes WHERE body = 'second'");
        Assert.Single(rows);

        var usage = UsageByIndex(db, "notes");
        Assert.True(usage["ix_notes_body"].Seeks >= 1, "the point lookup on body is served by ix_notes_body");
        Assert.True(usage["ix_notes_body"].RowsReturned >= 1);
        Assert.NotNull(usage["ix_notes_body"].LastUsedUtc);

        Assert.Equal(0, usage["ix_notes_class1"].Seeks);
        Assert.Equal(0, usage["ix_notes_class1"].Scans);
        Assert.Null(usage["ix_notes_class1"].LastUsedUtc);
    }

    [Fact]
    public void BTreeRangeScan_MovesTheScansOfTheIndex_NotTheSeeks()
    {
        var db = Open("directory", Path.Combine(_root, "scans"));
        CreateNotes(db);
        db.ExecuteSQL("CREATE INDEX ix_notes_class1 ON notes (classification1) USING BTREE");

        var rows = db.ExecuteQuery("SELECT * FROM notes WHERE classification1 >= 10");
        Assert.Equal(2, rows.Count);

        var usage = UsageByIndex(db, "notes")["ix_notes_class1"];
        Assert.True(usage.Scans >= 1, "the range scan is served by the B-tree index");
        Assert.True(usage.RowsReturned >= 2);
        Assert.Equal(0, usage.Seeks);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void IndexUsage_AnswersTheSameCatalogueRows_AfterAReopen(string mode)
    {
        var path = Path.Combine(_root, "reopen_" + mode);
        var db = Open(mode, path);
        CreateNotes(db);
        db.ExecuteSQL("CREATE INDEX ix_notes_body ON notes (body)");
        db.ExecuteSQL("INSERT INTO notes (id, body, classification1, classification2) VALUES (3, 'third', 12, 22)");
        var before = db.ExecuteQuery(
            "SELECT index_name, is_primary, index_type, seeks, scans, rows_returned, last_used FROM information_schema.index_usage WHERE table_name = 'notes' ORDER BY index_name");
        Assert.Contains(before, row => Convert.ToString(row["index_name"]) == "ix_notes_body");
        db.Flush();
        (db as IDisposable)?.Dispose();
        _opened.Remove(db);

        var reopened = Open(mode, path);
        var after = reopened.ExecuteQuery(
            "SELECT index_name, is_primary, index_type, seeks, scans, rows_returned, last_used FROM information_schema.index_usage WHERE table_name = 'notes' ORDER BY index_name");

        Assert.Equal(RowsAsText(before), RowsAsText(after));
        Assert.All(after, row =>
        {
            Assert.Equal(0L, Convert.ToInt64(row["seeks"]));
            Assert.Equal(0L, Convert.ToInt64(row["scans"]));
            Assert.Equal(0L, Convert.ToInt64(row["rows_returned"]));
            Assert.True(row["last_used"] is null or DBNull, "counters reset when the database is opened");
        });
    }

    [Fact]
    public void PragmaIndexUsage_AnswersTheSameCountersAsTheView_AndNoRowsForAnUnknownTable()
    {
        var db = Open("directory", Path.Combine(_root, "pragma"));
        CreateNotes(db);
        db.ExecuteSQL("CREATE INDEX ix_notes_body ON notes (body)");
        db.ExecuteQuery("SELECT id FROM notes WHERE body = 'first'");

        var pragmaRows = db.ExecuteQuery("PRAGMA index_usage('notes')");
        var tableValued = db.ExecuteQuery("SELECT * FROM pragma_index_usage('notes')");
        var viewRows = db.ExecuteQuery(
            "SELECT index_name, seeks, scans, rows_returned FROM information_schema.index_usage WHERE table_name = 'notes'");

        Assert.Equal(pragmaRows.Count, tableValued.Count);
        var fromPragma = Assert.Single(pragmaRows, row => Convert.ToString(row["index_name"]) == "ix_notes_body");
        var fromView = Assert.Single(viewRows, row => Convert.ToString(row["index_name"]) == "ix_notes_body");
        Assert.Equal(Convert.ToInt64(fromView["seeks"]), Convert.ToInt64(fromPragma["seeks"]));
        Assert.Equal(Convert.ToInt64(fromView["rows_returned"]), Convert.ToInt64(fromPragma["rows_returned"]));
        Assert.True(Convert.ToInt64(fromPragma["seeks"]) >= 1);

        Assert.Empty(db.ExecuteQuery("PRAGMA index_usage('no_such_table')"));
    }

    [Fact]
    public void IndexOnTheKeyColumn_IsAdvisedAsRedundantWithThePrimaryKey_AndIsNotReportedPrimary()
    {
        var db = Open("directory", Path.Combine(_root, "pk_advice"));
        CreateNotes(db);
        db.ExecuteSQL("CREATE INDEX ix_plain ON notes (id)");

        var advice = Assert.Single(db.ExecuteQuery(
            "SELECT index_name, index_columns, redundant_with, reason FROM information_schema.index_redundancy WHERE table_name = 'notes'"));

        Assert.Equal("ix_plain", Convert.ToString(advice["index_name"]));
        Assert.Equal("id", Convert.ToString(advice["index_columns"]));

        // Issue #1061: the key's own index is named <table>_pkey, which is the name the advice reports.
        Assert.Equal("notes_pkey", Convert.ToString(advice["redundant_with"]));
        Assert.Equal("PRIMARY KEY", Convert.ToString(advice["reason"]));

        var catalogue = db.ExecuteQuery(
            "SELECT index_name, is_primary FROM information_schema.indexes WHERE table_name = 'notes' AND index_name = 'ix_plain'");
        Assert.Equal("NO", Convert.ToString(Assert.Single(catalogue)["is_primary"]));
        var key = Assert.Single(db.ExecuteQuery(
            "SELECT is_primary FROM information_schema.indexes WHERE table_name = 'notes' AND index_name = 'notes_pkey'"));
        Assert.Equal("YES", Convert.ToString(key["is_primary"]));
    }

    [Fact]
    public void CompositeKey_ReportsIsPrimaryOnTheKeysOwnRowsOnly()
    {
        var db = Open("directory", Path.Combine(_root, "composite_pk"));
        db.ExecuteSQL("CREATE TABLE pairs (a INTEGER, b INTEGER, note TEXT, PRIMARY KEY (a, b))");
        db.ExecuteSQL("CREATE INDEX ix_pairs_note ON pairs (note)");

        var keyRows = db.ExecuteQuery(
            "SELECT index_name, column_name, is_primary FROM information_schema.indexes WHERE table_name = 'pairs' AND is_primary = 'YES' ORDER BY column_name");
        Assert.Equal(2, keyRows.Count);
        Assert.All(keyRows, row => Assert.Equal("pairs_pkey", Convert.ToString(row["index_name"])));

        var userIndex = Assert.Single(db.ExecuteQuery(
            "SELECT is_primary FROM information_schema.indexes WHERE table_name = 'pairs' AND index_name = 'ix_pairs_note'"));
        Assert.Equal("NO", Convert.ToString(userIndex["is_primary"]));
    }

    [Fact]
    public void Redundancy_ReportsLeadingPrefixAndSubset_AndNeverAUniqueConstraint()
    {
        var db = Open("directory", Path.Combine(_root, "advice"));
        db.ExecuteSQL("CREATE TABLE wide (id INTEGER PRIMARY KEY, a INTEGER, b INTEGER, c INTEGER)");
        db.ExecuteSQL("CREATE INDEX ix_a ON wide (a)");
        db.ExecuteSQL("CREATE INDEX ix_a_b ON wide (a, b)");
        db.ExecuteSQL("CREATE INDEX ix_a_c_b ON wide (a, c, b)");
        db.ExecuteSQL("CREATE INDEX ix_c ON wide (c)");

        var advice = db.ExecuteQuery(
            "SELECT index_name, redundant_with, reason FROM information_schema.index_redundancy WHERE table_name = 'wide'");
        var byIndex = advice.ToDictionary(
            row => Convert.ToString(row["index_name"])!, row => row, StringComparer.OrdinalIgnoreCase);

        // ix_a is a leading prefix of ix_a_b: the wider index serves every lookup ix_a serves.
        Assert.Equal("LEADING PREFIX", Convert.ToString(byIndex["ix_a"]["reason"]));
        Assert.Equal("ix_a_b", Convert.ToString(byIndex["ix_a"]["redundant_with"]));

        // ix_a_b is a subset of ix_a_c_b (same leading column, not a prefix of it).
        Assert.Equal("SUBSET", Convert.ToString(byIndex["ix_a_b"]["reason"]));
        Assert.Equal("ix_a_c_b", Convert.ToString(byIndex["ix_a_b"]["redundant_with"]));

        // ix_c serves a path nothing else does; the widest index covers everything.
        Assert.False(byIndex.ContainsKey("ix_c"));
        Assert.False(byIndex.ContainsKey("ix_a_c_b"));
    }

    [Fact]
    public void Redundancy_ReportsDuplicateKeyColumns_AndNeverAUniqueIndexOnAPrefix()
    {
        var db = Open("directory", Path.Combine(_root, "advice_unique"));
        db.ExecuteSQL("CREATE TABLE strong (id INTEGER PRIMARY KEY, a INTEGER, b INTEGER)");
        db.ExecuteSQL("CREATE UNIQUE INDEX ux_a ON strong (a)");
        db.ExecuteSQL("CREATE INDEX ix_a_b ON strong (a, b)");
        db.ExecuteSQL("CREATE TABLE dupes (id INTEGER PRIMARY KEY, x INTEGER)");
        db.ExecuteSQL("CREATE INDEX ix_x1 ON dupes (x)");
        db.ExecuteSQL("CREATE INDEX ix_x2 ON dupes (x)");

        // A unique index on a prefix of a wider index enforces a constraint the wider one does not: no advice.
        Assert.Empty(db.ExecuteQuery(
            "SELECT index_name FROM information_schema.index_redundancy WHERE table_name = 'strong'"));

        // Two indexes on the same key columns: the later declaration is the duplicate.
        var duplicate = Assert.Single(db.ExecuteQuery(
            "SELECT index_name, redundant_with, reason FROM information_schema.index_redundancy WHERE table_name = 'dupes'"));
        Assert.Equal("ix_x2", Convert.ToString(duplicate["index_name"]));
        Assert.Equal("ix_x1", Convert.ToString(duplicate["redundant_with"]));
        Assert.Equal("DUPLICATE", Convert.ToString(duplicate["reason"]));
    }

    [Fact]
    public void Redundancy_KeepsAnsweringTheSameRowsAfterAReopen()
    {
        var path = Path.Combine(_root, "advice_reopen");
        var db = Open("directory", path);
        CreateNotes(db);
        db.ExecuteSQL("CREATE INDEX ix_plain ON notes (id)");
        var before = db.ExecuteQuery(
            "SELECT index_name, reason FROM information_schema.index_redundancy WHERE table_name = 'notes'");
        db.Flush();
        (db as IDisposable)?.Dispose();
        _opened.Remove(db);

        var after = Open("directory", path).ExecuteQuery(
            "SELECT index_name, reason FROM information_schema.index_redundancy WHERE table_name = 'notes'");

        Assert.Equal(RowsAsText(before), RowsAsText(after));
    }

    [Fact]
    public void InformationSchemaViewColumns_DeclareTheTwoNewViews()
    {
        Assert.NotNull(SharpCoreDB.Services.SqlParser.InformationSchemaViewColumns("index_usage"));
        Assert.NotNull(SharpCoreDB.Services.SqlParser.InformationSchemaViewColumns("index_redundancy"));
    }

    private static void CreateNotes(IDatabase db)
    {
        db.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT, classification1 INTEGER, classification2 INTEGER)");
        db.ExecuteSQL("INSERT INTO notes (id, body, classification1, classification2) VALUES (1, 'first', 10, 20)");
        db.ExecuteSQL("INSERT INTO notes (id, body, classification1, classification2) VALUES (2, 'second', 11, 21)");
    }

    private static Dictionary<string, IndexUsageSnapshot> UsageByIndex(IDatabase db, string tableName)
    {
        var usage = new Dictionary<string, IndexUsageSnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in db.ExecuteQuery(
            $"SELECT index_name, seeks, scans, rows_returned, last_used FROM information_schema.index_usage WHERE table_name = '{tableName}'"))
        {
            usage[Convert.ToString(row["index_name"])!] = new IndexUsageSnapshot(
                Convert.ToInt64(row["seeks"]),
                Convert.ToInt64(row["scans"]),
                Convert.ToInt64(row["rows_returned"]),
                row["last_used"] is null or DBNull
                    ? null
                    : DateTime.Parse(Convert.ToString(row["last_used"])!, System.Globalization.CultureInfo.InvariantCulture));
        }

        return usage;
    }

    private static List<string> RowsAsText(List<Dictionary<string, object>> rows) =>
    [
        .. rows.Select(row => string.Join(
            "|",
            row.OrderBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase)
                .Select(entry => $"{entry.Key}={entry.Value}")))
    ];

    private IDatabase Open(string mode, string path)
    {
        var db = mode switch
        {
            "single-file" => _factory.CreateWithOptions(path, "pw", DatabaseOptions.CreateSingleFileDefault()),
            "page-based" => _factory.Create(path, "pw", config: new DatabaseConfig { StorageEngineType = StorageEngineType.PageBased }),
            _ => _factory.Create(path, "pw"),
        };

        _opened.Add(db);
        return db;
    }
}
