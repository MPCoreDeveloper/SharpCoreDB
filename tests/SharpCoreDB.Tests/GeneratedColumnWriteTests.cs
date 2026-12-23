// <copyright file="GeneratedColumnWriteTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// A user statement may not write a computed generated column (<c>GENERATED ALWAYS AS (expr) [STORED|VIRTUAL]</c>), as
/// in SQLite: an INSERT naming one fails with <c>cannot INSERT into generated column "total"</c>, an UPDATE, UPDATE …
/// FROM or upsert DO UPDATE assigning one with <c>cannot UPDATE generated column "total"</c>, and an INSERT without a
/// column list supplies values for the other columns only. Up to PR #876 the value was silently ignored and recomputed.
/// Every statement shape runs on directory and single-file storage, through every entry point that parses a statement
/// (plain, parameterised, prepared, batched), and the internal row copies (ALTER TABLE, rename, reopen, backup) keep
/// working.
/// </summary>
public sealed class GeneratedColumnWriteTests : IDisposable
{
    private const string ItemsDdl =
        "CREATE TABLE items (id INTEGER PRIMARY KEY, qty INTEGER, price DECIMAL, " +
        "total DECIMAL GENERATED ALWAYS AS (qty * price) STORED, doubled INTEGER AS (qty * 2) VIRTUAL)";

    private const string SeedRow = "INSERT INTO items (id, qty, price) VALUES (1, 3, 2.5)";
    private const string InsertTotal = "cannot INSERT into generated column \"total\"";
    private const string UpdateTotal = "cannot UPDATE generated column \"total\"";
    private const string Directory = "directory";
    private const string SingleFile = "single-file";

    private readonly ServiceProvider _provider;
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_GenWrites_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    public GeneratedColumnWriteTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _provider = services.BuildServiceProvider();
        _factory = _provider.GetRequiredService<DatabaseFactory>();
        System.IO.Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        foreach (var db in _opened)
        {
            (db as IDisposable)?.Dispose();
        }

        _provider.Dispose();
        try
        {
            System.IO.Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup of a temp directory.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup of a temp directory.
        }
    }

    [Theory]
    [InlineData(Directory, "INSERT INTO items (id, qty, price, total) VALUES (2, 3, 2.5, 99)", InsertTotal)]
    [InlineData(SingleFile, "INSERT INTO items (id, qty, price, total) VALUES (2, 3, 2.5, 99)", InsertTotal)]
    [InlineData(Directory, "INSERT INTO items (id, qty, price, \"DOUBLED\") VALUES (2, 3, 2.5, 99), (3, 1, 1, 5)", "cannot INSERT into generated column \"doubled\"")]
    [InlineData(SingleFile, "INSERT INTO items (id, qty, price, \"DOUBLED\") VALUES (2, 3, 2.5, 99), (3, 1, 1, 5)", "cannot INSERT into generated column \"doubled\"")]
    [InlineData(Directory, "INSERT INTO items (id, qty, price, total) SELECT id + 10, qty, price, 99 FROM items", InsertTotal)]
    [InlineData(SingleFile, "INSERT INTO items (id, qty, price, total) SELECT id + 10, qty, price, 99 FROM items", InsertTotal)]
    [InlineData(Directory, "WITH s AS (SELECT 5 AS id) INSERT INTO items (id, qty, price, total) SELECT id, 1, 1, 99 FROM s", InsertTotal)]
    [InlineData(SingleFile, "WITH s AS (SELECT 5 AS id) INSERT INTO items (id, qty, price, total) SELECT id, 1, 1, 99 FROM s", InsertTotal)]
    [InlineData(Directory, "INSERT OR REPLACE INTO items (id, qty, price, total) VALUES (1, 3, 2.5, 99)", InsertTotal)]
    [InlineData(SingleFile, "INSERT OR REPLACE INTO items (id, qty, price, total) VALUES (1, 3, 2.5, 99)", InsertTotal)]
    [InlineData(Directory, "REPLACE INTO items (id, qty, price, total) VALUES (1, 3, 2.5, 99)", InsertTotal)]
    [InlineData(SingleFile, "REPLACE INTO items (id, qty, price, total) VALUES (1, 3, 2.5, 99)", InsertTotal)]
    [InlineData(Directory, "INSERT INTO items (id, qty, price, total) VALUES (2, 3, 2.5, 99) RETURNING total", InsertTotal)]
    [InlineData(SingleFile, "INSERT INTO items (id, qty, price, total) VALUES (2, 3, 2.5, 99) RETURNING total", InsertTotal)]
    [InlineData(Directory, "INSERT INTO items (id, qty, price) VALUES (1, 4, 2) ON CONFLICT (id) DO UPDATE SET total = 99", UpdateTotal)]
    [InlineData(SingleFile, "INSERT INTO items (id, qty, price) VALUES (1, 4, 2) ON CONFLICT (id) DO UPDATE SET total = 99", UpdateTotal)]
    [InlineData(Directory, "UPDATE items SET total = 99 WHERE id = 1", UpdateTotal)]
    [InlineData(SingleFile, "UPDATE items SET total = 99 WHERE id = 1", UpdateTotal)]
    [InlineData(Directory, "UPDATE items SET qty = 4, items.doubled = qty + 1", "cannot UPDATE generated column \"doubled\"")]
    [InlineData(SingleFile, "UPDATE items SET qty = 4, items.doubled = qty + 1", "cannot UPDATE generated column \"doubled\"")]
    [InlineData(Directory, "UPDATE items SET total = (SELECT 99) WHERE id = 1", UpdateTotal)]
    [InlineData(SingleFile, "UPDATE items SET total = (SELECT 99) WHERE id = 1", UpdateTotal)]
    [InlineData(Directory, "UPDATE items SET total = 99 WHERE id = 1 RETURNING total", UpdateTotal)]
    [InlineData(SingleFile, "UPDATE items SET total = 99 WHERE id = 1 RETURNING total", UpdateTotal)]
    [InlineData(Directory, "INSERT INTO items VALUES (2, 3, 2.5, 99, 98)", "table items has 3 columns but 5 values were supplied")]
    [InlineData(SingleFile, "INSERT INTO items VALUES (2, 3, 2.5, 99, 98)", "table items has 3 columns but 5 values were supplied")]
    [InlineData(Directory, "INSERT INTO items SELECT id + 10, qty, price, total FROM items", "table items has 3 columns but 4 values were supplied")]
    [InlineData(SingleFile, "INSERT INTO items SELECT id + 10, qty, price, total FROM items", "table items has 3 columns but 4 values were supplied")]
    public void Statement_WritingGeneratedColumn_IsRefused_AndChangesNothing(string mode, string sql, string message)
    {
        var db = Seeded(mode, "refused");

        var error = Assert.Throws<InvalidOperationException>(() => Run(db, sql));

        Assert.Equal(message, error.Message);
        AssertSeedRowUnchanged(db);
    }

    [Theory]
    [InlineData(Directory)]
    [InlineData(SingleFile)]
    public void UpdateFrom_AssigningGeneratedColumn_IsRefused(string mode)
    {
        var db = Seeded(mode, "update_from");
        db.ExecuteSQL("CREATE TABLE src (id INTEGER, v INTEGER)");
        db.ExecuteSQL("INSERT INTO src VALUES (1, 7)");

        var error = Assert.Throws<InvalidOperationException>(
            () => db.ExecuteSQL("UPDATE items SET total = src.v FROM src WHERE items.id = src.id"));

        Assert.Equal(UpdateTotal, error.Message);
        AssertSeedRowUnchanged(db);
    }

    [Theory]
    [InlineData(Directory)]
    [InlineData(SingleFile)]
    public void ParameterisedAndPreparedStatements_WritingGeneratedColumn_AreRefused(string mode)
    {
        var db = Seeded(mode, "parameters");
        var insert = "INSERT INTO items (id, qty, price, total) VALUES (@id, @q, @p, @t)";
        var insertParameters = new Dictionary<string, object?> { ["id"] = 2, ["q"] = 3, ["p"] = 2.5m, ["t"] = 99m };
        var update = "UPDATE items SET total = @t WHERE id = @id";
        var updateParameters = new Dictionary<string, object?> { ["id"] = 1, ["t"] = 99m };

        Assert.Equal(InsertTotal, Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL(insert, insertParameters)).Message);
        Assert.Equal(UpdateTotal, Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL(update, updateParameters)).Message);
        Assert.Equal(InsertTotal, Assert.Throws<InvalidOperationException>(() => db.ExecutePrepared(db.Prepare(insert), insertParameters)).Message);
        Assert.Equal(UpdateTotal, Assert.Throws<InvalidOperationException>(() => db.ExecutePrepared(db.Prepare(update), updateParameters)).Message);
        AssertSeedRowUnchanged(db);
    }

    [Theory]
    [InlineData(Directory)]
    [InlineData(SingleFile)]
    public void BatchStatements_WritingGeneratedColumn_AreRefused(string mode)
    {
        var db = Seeded(mode, "batch");

        Assert.Equal(InsertTotal, Assert.Throws<InvalidOperationException>(() => db.ExecuteBatchSQL(
            ["INSERT INTO items (id, qty, price, total) VALUES (2, 3, 2.5, 99)", "INSERT INTO items (id, qty, price, total) VALUES (3, 3, 2.5, 99)"])).Message);
        Assert.Equal(UpdateTotal, Assert.Throws<InvalidOperationException>(() => db.ExecuteBatchSQL(
            ["UPDATE items SET total = 99 WHERE id = 1"])).Message);
        Assert.Equal("table items has 3 columns but 4 values were supplied", Assert.Throws<InvalidOperationException>(() => db.ExecuteBatchSQL(
            ["INSERT INTO items VALUES (2, 3, 2.5, 99)", "INSERT INTO items VALUES (3, 3, 2.5, 99)"])).Message);
        if (mode == Directory)
        {
            Assert.Equal(UpdateTotal, Assert.Throws<InvalidOperationException>(() => db.ExecuteBatchPrepared(
                "UPDATE items SET total = @t WHERE id = @id", [new Dictionary<string, object?> { ["@id"] = 1, ["@t"] = 99m }])).Message);
        }

        AssertSeedRowUnchanged(db);
    }

    [Theory]
    [InlineData(Directory)]
    [InlineData(SingleFile)]
    public void AllowedWrites_ComputeTheGeneratedColumns_AndSurviveReopen(string mode)
    {
        var db = Seeded(mode, "allowed");

        // Without a column list the values fill the writable columns only.
        db.ExecuteSQL("INSERT INTO items VALUES (2, 4, 1.5)");
        db.ExecuteSQL("INSERT INTO items SELECT id + 10, qty, price FROM items WHERE id = 2");
        db.ExecuteSQL("INSERT INTO items (id, qty, price) VALUES (@id, @q, @p)", new Dictionary<string, object?> { ["id"] = 3, ["q"] = 5, ["p"] = 2m });
        db.ExecuteBatchSQL(["INSERT INTO items (id, qty, price) VALUES (4, 1, 10)", "INSERT INTO items VALUES (5, 2, 10)"]);

        // An UPDATE of a base column recomputes; SET total = DEFAULT (PostgreSQL's spelling) leaves it computed.
        db.ExecuteSQL("UPDATE items SET qty = 10 WHERE id = 1");
        db.ExecuteSQL("UPDATE items SET total = DEFAULT, price = 3 WHERE id = 2");
        db.ExecuteBatchSQL(["UPDATE items SET qty = 7 WHERE id = 4", "UPDATE items SET qty = 8, price = 1 WHERE id = 5"]);
        db.ExecuteSQL("INSERT INTO items (id, qty, price) VALUES (3, 6, 9) ON CONFLICT (id) DO UPDATE SET qty = excluded.qty");
        db.ExecuteSQL("INSERT INTO items DEFAULT VALUES");

        string[] expected =
        [
            "1|10|2.5|25|20",
            "2|4|3|12|8",
            "3|6|2|12|12",
            "4|7|10|70|14",
            "5|8|1|8|16",
            "12|4|1.5|6|8",
            "13||||",
        ];
        Assert.Equal(expected, Rows(db));

        Close(db);
        Assert.Equal(expected, Rows(Open(mode, "allowed")));
    }

    [Theory]
    [InlineData(Directory)]
    [InlineData(SingleFile)]
    public void ImplicitColumnList_SkipsAGeneratedColumnBetweenOthers(string mode)
    {
        var db = Open(mode, "middle");
        db.ExecuteSQL("CREATE TABLE m (id INTEGER PRIMARY KEY, twice INTEGER GENERATED ALWAYS AS (n * 2) STORED, n INTEGER)");

        db.ExecuteSQL("INSERT INTO m VALUES (1, 21)");

        var row = Assert.Single(db.ExecuteQuery("SELECT id, twice, n FROM m"));
        Assert.Equal("1|42|21", string.Join('|', Text(row["id"]), Text(row["twice"]), Text(row["n"])));
    }

    [Theory]
    [InlineData(Directory)]
    [InlineData(SingleFile)]
    public void ExecuteBatchPrepared_UpdatingABaseColumn_RecomputesTheGeneratedColumns(string mode)
    {
        if (mode == SingleFile)
        {
            return; // ExecuteBatchPrepared is a directory-storage API (single-file refuses it with NotSupportedException).
        }

        var db = Seeded(mode, "batch_prepared");

        int updated = db.ExecuteBatchPrepared(
            "UPDATE items SET qty = @q WHERE id = @id", [new Dictionary<string, object?> { ["@id"] = 1, ["@q"] = 10 }]);

        Assert.Equal(1, updated);
        Assert.Equal(["1|10|2.5|25|20"], Rows(db));
    }

    [Theory]
    [InlineData(Directory)]
    [InlineData(SingleFile)]
    public void UpdateByPrimaryKey_RecomputesTheGeneratedColumns(string mode)
    {
        var db = Seeded(mode, "by_pk");

        Assert.True(db.UpdateByPrimaryKey("items", 1, new Dictionary<string, object> { ["qty"] = 10, ["total"] = 99m }));

        Assert.Equal(["1|10|2.5|25|20"], Rows(db));
    }

    [Theory]
    [InlineData(Directory)]
    [InlineData(SingleFile)]
    public void InternalRowCopies_KeepWorking_OnATableWithGeneratedColumns(string mode)
    {
        var db = Seeded(mode, "copies");
        db.ExecuteSQL("INSERT INTO items VALUES (2, 4, 1.5)");

        db.ExecuteSQL("ALTER TABLE items ADD COLUMN note TEXT");
        db.ExecuteSQL("ALTER TABLE items RENAME COLUMN note TO remark");
        db.ExecuteSQL("ALTER TABLE items DROP COLUMN remark");
        db.ExecuteSQL("ALTER TABLE items RENAME TO goods");
        db.ExecuteSQL("ALTER TABLE goods RENAME TO items");
        db.ExecuteSQL("UPDATE items SET qty = qty + 1");
        string[] expected = ["1|4|2.5|10|8", "2|5|1.5|7.5|10"];
        Assert.Equal(expected, Rows(db));

        var backupPath = Path.Combine(_root, mode == SingleFile ? "copies_backup.scdb" : "copies_backup");
        var backup = _factory.CreateBackup(db, backupPath, "pw2");
        Assert.True(backup.Success, backup.ErrorMessage);

        Close(db);
        Assert.Equal(expected, Rows(Open(mode, "copies")));

        var restored = mode == SingleFile
            ? _factory.CreateWithOptions(backupPath, "pw2", DatabaseOptions.CreateSingleFileDefault())
            : _factory.Create(backupPath, "pw2");
        _opened.Add(restored);
        Assert.Equal(expected, Rows(restored));
        Assert.Equal(
            InsertTotal,
            Assert.Throws<InvalidOperationException>(() => restored.ExecuteSQL("INSERT INTO items (id, qty, price, total) VALUES (9, 1, 1, 1)")).Message);
    }

    [Theory]
    [InlineData(SqlDialectKind.Native, InsertTotal, UpdateTotal)]
    [InlineData(SqlDialectKind.Sqlite, InsertTotal, UpdateTotal)]
    [InlineData(SqlDialectKind.TSql, InsertTotal, UpdateTotal)]
    [InlineData(SqlDialectKind.Postgres, "cannot insert a non-DEFAULT value into column \"total\"", "column \"total\" can only be updated to DEFAULT")]
    public void EveryProfile_RefusesTheWrite_InItsOwnWording(SqlDialectKind dialect, string insertMessage, string updateMessage)
    {
        foreach (var mode in new[] { Directory, SingleFile })
        {
            var path = Path.Combine(_root, $"profile_{dialect}_{mode}" + (mode == SingleFile ? ".scdb" : string.Empty));
            var db = _factory.Create(path, "pw", config: new DatabaseConfig { SqlDialect = dialect });
            _opened.Add(db);
            db.ExecuteSQL(ItemsDdl);
            db.ExecuteSQL(SeedRow);

            Assert.Equal(insertMessage, Assert.Throws<InvalidOperationException>(
                () => db.ExecuteSQL("INSERT INTO items (id, qty, price, total) VALUES (2, 3, 2.5, 99)")).Message);
            Assert.Equal(updateMessage, Assert.Throws<InvalidOperationException>(
                () => db.ExecuteSQL("UPDATE items SET total = 99")).Message);

            db.ExecuteSQL("UPDATE items SET total = DEFAULT, qty = 4");
            Assert.Equal(["1|4|2.5|10|8"], Rows(db));
        }
    }

    private static void Run(IDatabase db, string sql)
    {
        if (sql.Contains("RETURNING", StringComparison.Ordinal))
        {
            _ = db.ExecuteQuery(sql);
        }
        else
        {
            db.ExecuteSQL(sql);
        }
    }

    private static void AssertSeedRowUnchanged(IDatabase db) => Assert.Equal(["1|3|2.5|7.5|6"], Rows(db));

    private static string[] Rows(IDatabase db) =>
        [.. db.ExecuteQuery("SELECT id, qty, price, total, doubled FROM items ORDER BY id")
            .Select(static row => string.Join('|', Text(row["id"]), Text(row["qty"]), Text(row["price"]), Text(row["total"]), Text(row["doubled"])))];

    private static string Text(object? value) =>
        value is null or DBNull ? string.Empty : Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;

    private IDatabase Seeded(string mode, string name)
    {
        var db = Open(mode, name);
        db.ExecuteSQL(ItemsDdl);
        db.ExecuteSQL(SeedRow);
        return db;
    }

    private void Close(IDatabase db)
    {
        _opened.Remove(db);
        (db as IDisposable)?.Dispose();
    }

    private IDatabase Open(string mode, string name)
    {
        var db = mode == SingleFile
            ? _factory.CreateWithOptions(Path.Combine(_root, $"{name}.scdb"), "pw", DatabaseOptions.CreateSingleFileDefault())
            : _factory.Create(Path.Combine(_root, name), "pw");
        _opened.Add(db);
        return db;
    }
}
