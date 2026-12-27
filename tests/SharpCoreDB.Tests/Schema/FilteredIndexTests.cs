// <copyright file="FilteredIndexTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Schema;

using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Filtered indexes (issue #936): <c>CREATE [UNIQUE] INDEX … WHERE &lt;pred&gt;</c>. The predicate used to be dropped in
/// silence — the definition registered was an unfiltered index, so a filtered <c>UNIQUE</c> index refused rows SQL
/// Server excludes. It is the index's filter now: the engine's index still holds every row (a lookup answers a
/// superset) and a <c>UNIQUE</c> filtered index constrains exactly the rows the predicate selects — which is what lets
/// <c>WHERE email IS NOT NULL</c> sit beside two NULL rows and still refuse the second <c>a@example.com</c>.
/// </summary>
public sealed class FilteredIndexTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_FilteredIndex_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    public FilteredIndexTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public static TheoryData<string> Modes => new() { "directory", "page-based", "single-file" };

    public void Dispose()
    {
        foreach (var db in this._opened)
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
            if (Directory.Exists(this._root))
            {
                Directory.Delete(this._root, true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of a temp directory.
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void UniqueFilteredIndex_AllowsRowsThePredicateExcludes_AndRefusesADuplicateInside(string mode)
    {
        var db = Open(mode, Path.Combine(this._root, "insert_" + mode));
        CreateUsers(db);
        db.ExecuteSQL("CREATE UNIQUE INDEX ux_users_email ON users(email) WHERE email IS NOT NULL");

        // The rows the predicate excludes are not in the index at all: two NULL emails are ordinary rows.
        db.ExecuteSQL("INSERT INTO users (id, email) VALUES (1, NULL), (2, NULL)");
        Assert.Equal(3, db.ExecuteQuery("SELECT id FROM users").Count);

        // The second a@example.com is inside the index and is refused, whichever layout stored it.
        var duplicate = Assert.Throws<InvalidOperationException>(() =>
            db.ExecuteSQL("INSERT INTO users (id, email) VALUES (3, 'a@example.com')"));
        Assert.Contains("email", duplicate.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(3, db.ExecuteQuery("SELECT id FROM users").Count);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void UniqueFilteredIndex_IsStillEnforcedAfterAReopen(string mode)
    {
        var path = Path.Combine(this._root, "reopen_" + mode);
        var db = Open(mode, path);
        CreateUsers(db);
        db.ExecuteSQL("CREATE UNIQUE INDEX ux_users_email ON users(email) WHERE email IS NOT NULL");
        db.ExecuteSQL("INSERT INTO users (id, email) VALUES (1, NULL), (2, NULL)");
        db.Flush();
        (db as IDisposable)?.Dispose();
        this._opened.Remove(db);

        var reopened = Open(mode, path);
        Assert.Equal(3, reopened.ExecuteQuery("SELECT id FROM users").Count);
        var duplicate = Assert.Throws<InvalidOperationException>(() =>
            reopened.ExecuteSQL("INSERT INTO users (id, email) VALUES (3, 'a@example.com')"));
        Assert.Contains("email", duplicate.Message, StringComparison.OrdinalIgnoreCase);

        // A row the predicate excludes is still free to arrive.
        reopened.ExecuteSQL("INSERT INTO users (id, email) VALUES (4, NULL)");
        Assert.Equal(4, reopened.ExecuteQuery("SELECT id FROM users").Count);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void UniqueFilteredIndex_OverExistingRows_CountsOnlyTheRowsThePredicateSelects(string mode)
    {
        var db = Open(mode, Path.Combine(this._root, "existing_" + mode));
        CreateUsers(db);
        db.ExecuteSQL("INSERT INTO users (id, email) VALUES (11, 'a@example.com')");

        // Both rows already hold a@example.com. A predicate that selects neither of them can be satisfied.
        db.ExecuteSQL("CREATE UNIQUE INDEX ux_never ON users(email) WHERE email = 'nobody@example.com'");

        // The predicate that selects both of them cannot: the statement is refused while the table holds the duplicate.
        var ex = Assert.Throws<InvalidOperationException>(() =>
            db.ExecuteSQL("CREATE UNIQUE INDEX ux_users_email ON users(email) WHERE email IS NOT NULL"));
        Assert.Contains("email", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Update_MovingARowIntoThePredicate_IsRefusedWhenItWouldDuplicate(string mode)
    {
        var db = Open(mode, Path.Combine(this._root, "update_" + mode));
        db.ExecuteSQL("CREATE TABLE items (id INTEGER PRIMARY KEY, code TEXT, active INTEGER)");
        db.ExecuteSQL("INSERT INTO items (id, code, active) VALUES (1, 'a', 0), (2, 'b', 1)");
        db.ExecuteSQL("CREATE UNIQUE INDEX ux_items_code ON items(code) WHERE active = 1");

        // 'a' joins the index: no other active row holds it.
        db.ExecuteSQL("UPDATE items SET active = 1 WHERE id = 1");

        // Now both rows are active: the first row cannot take the code the second one holds.
        var ex = Assert.Throws<InvalidOperationException>(() =>
            db.ExecuteSQL("UPDATE items SET code = 'b' WHERE id = 1"));
        Assert.Contains("code", ex.Message, StringComparison.OrdinalIgnoreCase);

        // Leaving the index frees the code, and the statement that failed a moment ago is allowed again.
        db.ExecuteSQL("UPDATE items SET active = 0 WHERE id = 2");
        db.ExecuteSQL("UPDATE items SET code = 'b' WHERE id = 1");
        Assert.Equal(2, db.ExecuteQuery("SELECT id FROM items WHERE code = 'b'").Count);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void CompositeFilteredUniqueIndex_IsEnforcedOverMatchingRowsOnly(string mode)
    {
        var db = Open(mode, Path.Combine(this._root, "composite_" + mode));
        db.ExecuteSQL("CREATE TABLE pairs (id INTEGER PRIMARY KEY, a TEXT, b TEXT, flag INTEGER)");
        db.ExecuteSQL("CREATE UNIQUE INDEX ux_pairs_ab ON pairs(a, b) WHERE flag = 1");

        // The pair repeats, but the second row is outside the index.
        db.ExecuteSQL("INSERT INTO pairs (id, a, b, flag) VALUES (1, 'x', 'y', 1), (2, 'x', 'y', 0)");

        // The same pair inside the index is refused.
        var ex = Assert.Throws<InvalidOperationException>(() =>
            db.ExecuteSQL("INSERT INTO pairs (id, a, b, flag) VALUES (3, 'x', 'y', 1)"));
        Assert.Contains("a", ex.Message, StringComparison.OrdinalIgnoreCase);

        // A different pair inside the index is fine.
        db.ExecuteSQL("INSERT INTO pairs (id, a, b, flag) VALUES (4, 'x', 'z', 1)");
        Assert.Equal(3, db.ExecuteQuery("SELECT id FROM pairs").Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SysIndexes_ReportsHasFilterAndTheFilterDefinition(bool singleFile)
    {
        using var host = new DialectProfileTestHost("SCDB_FilteredIndexCatalog", "fidxcat");
        var db = host.Open(SqlDialectKind.TSql, singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE [t] ([id] INTEGER PRIMARY KEY, [email] TEXT, [code] TEXT)");
            db.ExecuteSQL("CREATE UNIQUE INDEX [ux_email] ON [t] ([email]) WHERE [email] IS NOT NULL");
            db.ExecuteSQL("CREATE INDEX [ix_code] ON [t] ([code])");

            var filtered = Assert.Single(db.ExecuteQuery(
                "SELECT name, is_unique, has_filter, filter_definition FROM sys.indexes WHERE name = 'ux_email'"));
            Assert.Equal("1", Text(filtered["is_unique"]));
            Assert.Equal("1", Text(filtered["has_filter"]));
            Assert.Contains("email", Text(filtered["filter_definition"]), StringComparison.OrdinalIgnoreCase);

            var plain = Assert.Single(db.ExecuteQuery(
                "SELECT has_filter, filter_definition FROM sys.indexes WHERE name = 'ix_code'"));
            Assert.Equal("0", Text(plain["has_filter"]));
            Assert.True(
                plain["filter_definition"] is null or DBNull,
                $"an index over every row has no filter_definition: '{Text(plain["filter_definition"])}'");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void FilteredIndex_ReadsThePredicateWhole_AndTheClausesAroundIt(string mode)
    {
        var db = Open(mode, Path.Combine(this._root, "parse_" + mode));
        CreateUsers(db);

        // INCLUDE before WHERE, a string literal that holds " ON ", and WITH after the predicate: the filter is the
        // predicate and nothing else.
        db.ExecuteSQL(
            "CREATE UNIQUE INDEX ux_users_email ON users(email) INCLUDE (id) " +
            "WHERE email IS NOT NULL AND email <> 'x ON y' WITH (FILLFACTOR = 80)");

        Assert.True(db.TryGetTable("users", out var table));
        var definition = Assert.Single(
            table.RegisteredIndexDefinitions,
            static candidate => string.Equals(candidate.Name, "ux_users_email", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("email IS NOT NULL AND email <> 'x ON y'", definition.Filter);
        Assert.Equal("id", string.Join(",", definition.IncludedColumns ?? []));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void CreateIndex_WithoutWhereClause_IsStillAccepted_BesideAFilteredOne(string mode)
    {
        // The guard against over-refusing: the shared trailing-clause reader still reads USING / INCLUDE.
        var db = Open(mode, Path.Combine(this._root, "ok_" + mode));
        CreateUsers(db);

        db.ExecuteSQL("CREATE INDEX ix_filtered ON users(email) WHERE email IS NOT NULL");
        db.ExecuteSQL("CREATE NONCLUSTERED INDEX ix_users_email ON users(email) INCLUDE (id)");

        var row = Assert.Single(db.ExecuteQuery(
            "SELECT included_columns FROM information_schema.indexes WHERE table_name = 'users' AND index_name = 'ix_users_email'"));
        Assert.Equal("id", Convert.ToString(row["included_columns"]));
    }

    private static string Text(object? value) => value is null or DBNull ? string.Empty : Convert.ToString(value) ?? string.Empty;

    private static void CreateUsers(IDatabase db)
    {
        db.ExecuteSQL("CREATE TABLE users (id INTEGER PRIMARY KEY, email TEXT)");
        db.ExecuteSQL("INSERT INTO users (id, email) VALUES (10, 'a@example.com')");
    }

    private IDatabase Open(string mode, string path)
    {
        var db = mode switch
        {
            "single-file" => _factory.CreateWithOptions(path, "pw", DatabaseOptions.CreateSingleFileDefault()),
            "page-based" => _factory.Create(path, "pw", config: new DatabaseConfig { StorageEngineType = StorageEngineType.PageBased }),
            _ => _factory.Create(path, "pw"),
        };

        this._opened.Add(db);
        return db;
    }
}
