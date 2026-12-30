// <copyright file="CompiledWhereParityTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// Spec 019 T023 (#1136) R12 parity corpus for the compiled StructRow WHERE predicate: for every operator class,
/// NULL three-valued truth, affinity/coercion, quoting/alias, collation fallback, parameters/errors and DDL change,
/// <see cref="Database.ExecuteQueryFast"/> must return the same rows as the general <c>ExecuteQuery</c> evaluator.
/// Also pins the filtered-scan allocation canary (baseline 2,357 B per scanned row → post-T023 ~1,928 B).
/// </summary>
public sealed class CompiledWhereParityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_CompiledWhereParity_{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    private Database CreateDb(string password = "pw")
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        var factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        var db = (Database)factory.Create(_root, password);
        db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, name TEXT, age INTEGER, score REAL, note TEXT)");
        for (int i = 0; i < 60; i++)
        {
            var age = i % 7 == 0 ? "NULL" : (20 + i % 30).ToString(CultureInfo.InvariantCulture);
            var score = i % 5 == 0 ? "NULL" : (i * 0.5).ToString(CultureInfo.InvariantCulture);
            var note = i % 11 == 0 ? "NULL" : $"'{((i % 3 == 0) ? "A_b" : (i % 3 == 1 ? "axb" : "Zed"))}'";
            db.ExecuteSQL($"INSERT INTO docs VALUES ({i + 1}, 'User{i:D3}', {age}, {score}, {note})");
        }
        db.Flush();
        return db;
    }

    private static long[] Fast(Database db, string where) =>
        db.ExecuteQueryFast($"SELECT * FROM docs WHERE {where}")
            .Select(r => Convert.ToInt64(r.GetValueBoxed(0), CultureInfo.InvariantCulture))
            .OrderBy(static id => id)
            .ToArray();

    private static long[] General(Database db, string where) =>
        db.ExecuteQuery($"SELECT * FROM docs WHERE {where}")
            .Select(row => Convert.ToInt64(row["id"], CultureInfo.InvariantCulture))
            .OrderBy(static id => id)
            .ToArray();

    [Theory]
    [InlineData("id = 5")]
    [InlineData("id <> 5")]
    [InlineData("id != 5")]
    [InlineData("id < 5")]
    [InlineData("id <= 5")]
    [InlineData("id > 55")]
    [InlineData("id >= 55")]
    [InlineData("age > 30")]
    [InlineData("age >= 30 AND score < 10.0")]
    [InlineData("age > 30 OR id = 1")]
    [InlineData("age > 30 AND (score < 5.0 OR note IS NULL)")]
    [InlineData("NOT (age < 30)")]
    [InlineData("NOT (age > 30 OR score > 10.0)")]
    [InlineData("age IS NULL")]
    [InlineData("age IS NOT NULL")]
    [InlineData("score IS NULL OR score > 20.0")]
    [InlineData("age IN (21, 22, 23)")]
    [InlineData("age NOT IN (21, 22, NULL)")]
    [InlineData("age BETWEEN 25 AND 35")]
    [InlineData("age NOT BETWEEN 25 AND 35")]
    [InlineData("name LIKE 'User01%'")]
    [InlineData("name NOT LIKE 'User00%'")]
    [InlineData("note LIKE 'A\\_b' ESCAPE '\\'")]
    [InlineData("note LIKE 'a_b'")]
    [InlineData("note GLOB 'A?B'")]
    [InlineData("age = '30'")]
    [InlineData("id = 5.0")]
    [InlineData("score = 5.0")]
    [InlineData("age <> '30'")]
    [InlineData("name = 'User005'")]
    [InlineData("name > 'User050'")]
    [InlineData("age = 30 OR age IS NULL")]
    [InlineData("NOT (age = 30)")]
    [InlineData("length(name) = 7 AND age > 10")]
    [InlineData("(age > 20) AND (age < 40) AND NOT (age = 30)")]
    public void FastPath_MatchesGeneralEvaluator_ForOperatorCorpus(string where)
    {
        using var db = CreateDb();
        Assert.Equal(General(db, where), Fast(db, where));
    }

    [Fact]
    public void FastPath_StrictComparison_RespectsTheBoundaryAndNulls_IndependentOfTheGeneralPath()
    {
        using var db = CreateDb();
        // Row i=10 (id 11) has age exactly 30; row i=11 (id 12) has age 31.
        var gt30 = Fast(db, "age > 30");
        Assert.DoesNotContain(11L, gt30);
        Assert.Contains(12L, gt30);
        Assert.Equal(General(db, "age > 30"), gt30);

        var ge30 = Fast(db, "age >= 30");
        Assert.Contains(11L, ge30);
        Assert.Contains(12L, ge30);

        var lt30 = Fast(db, "age < 30");
        Assert.DoesNotContain(11L, lt30);
        Assert.DoesNotContain(12L, lt30);

        var isNull = Fast(db, "age IS NULL");
        Assert.NotEmpty(isNull);
        Assert.Equal(General(db, "age IS NULL"), isNull);
    }

    [Theory]
    [InlineData("\"age\" > 30")]
    [InlineData("[age] > 30")]
    [InlineData("`age` > 30")]
    [InlineData("docs.age > 30")]
    [InlineData("docs.\"age\" > 30")]
    public void FastPath_QuotedAndQualifiedColumns_MatchGeneralEvaluator(string where)
    {
        using var db = CreateDb();
        Assert.Equal(General(db, where), Fast(db, where));
    }

    [Fact]
    public void FastPath_WithDeclaredNonCaseSensitiveCollation_FallsBackAndMatchesGeneral()
    {
        using var db = CreateDb();
        db.ExecuteSQL("CREATE TABLE labels (id INTEGER PRIMARY KEY, label TEXT COLLATE NOCASE)");
        db.ExecuteSQL("INSERT INTO labels VALUES (1, 'Ada')");
        db.ExecuteSQL("INSERT INTO labels VALUES (2, 'ada')");
        db.ExecuteSQL("INSERT INTO labels VALUES (3, 'Bob')");
        db.Flush();

        var fast = db.ExecuteQueryFast("SELECT * FROM labels WHERE label = 'ada'")
            .Select(r => Convert.ToInt64(r.GetValueBoxed(0), CultureInfo.InvariantCulture)).Order().ToArray();
        var general = db.ExecuteQuery("SELECT * FROM labels WHERE label = 'ada'")
            .Select(r => Convert.ToInt64(r["id"], CultureInfo.InvariantCulture)).Order().ToArray();

        Assert.Equal(general, fast);
        Assert.Equal(new long[] { 1, 2 }, fast);
    }

    [Fact]
    public void FastPath_AfterDdlDropAndRecreate_UsesTheNewSchemaAndStillMatchesGeneral()
    {
        using var db = CreateDb();
        Assert.Equal(General(db, "age > 30"), Fast(db, "age > 30"));

        db.ExecuteSQL("DROP TABLE docs");
        db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, age TEXT)");
        db.ExecuteSQL("INSERT INTO docs VALUES (1, 'older')");
        db.ExecuteSQL("INSERT INTO docs VALUES (2, 'younger')");
        db.Flush();

        var fast = db.ExecuteQueryFast("SELECT * FROM docs WHERE age = 'older'")
            .Select(r => Convert.ToInt64(r.GetValueBoxed(0), CultureInfo.InvariantCulture)).ToArray();
        var general = db.ExecuteQuery("SELECT * FROM docs WHERE age = 'older'")
            .Select(r => Convert.ToInt64(r["id"], CultureInfo.InvariantCulture)).ToArray();
        Assert.Equal(general, fast);
        Assert.Equal(new long[] { 1 }, fast);
    }

    [Fact]
    public void FastPath_WithUnboundParameterPlaceholder_ThrowsTheSameMissingParameterErrorAsGeneral()
    {
        using var db = CreateDb();
        // ExecuteQueryFast has no parameter overload; an unbound placeholder must fail like ExecuteQuery instead of
        // silently matching no row. A placeholder inside a string literal is not a parameter.
        var fastException = Assert.Throws<ArgumentException>(
            () => _ = db.ExecuteQueryFast("SELECT * FROM docs WHERE age > @age").Count);
        var generalException = Assert.Throws<ArgumentException>(
            () => _ = db.ExecuteQuery("SELECT * FROM docs WHERE age > @age").Count);
        Assert.Contains("@age", fastException.Message);
        Assert.Contains("@age", generalException.Message);

        Assert.Equal(
            General(db, "name = '@age'"),
            Fast(db, "name = '@age'"));
    }

    [Fact]
    [Trait("Category", "Allocation")]
    public void FastPath_FilteredStructRowScan_AllocationCanary_StaysUnderCeiling()
    {
        const int rows = 1_000;
        const int warmOps = 5;
        const int measuredOps = 30;
        // Measured on this tree: baseline 2,357 B per scanned row; post-T023 1,928 B per scanned row. Ceiling 2,100
        // leaves deterministic allocation headroom while still failing if the per-row filter dictionary returns.
        const double CeilingBytesPerScannedRow = 2_100;

        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        var factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        using var db = (Database)factory.Create(_root, "pw");
        db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, name TEXT, age INTEGER, score REAL)");
        var batch = new List<object[]>(rows);
        for (int i = 0; i < rows; i++)
        {
            batch.Add([i + 1, $"User{i:D4}", 20 + i % 50, i * 0.5]);
        }
        db.InsertBatch("docs", batch, ["id", "name", "age", "score"]);
        db.Flush();

        const string sql = "SELECT * FROM docs WHERE age > 30 AND score < 400.0";
        for (int i = 0; i < warmOps; i++) _ = db.ExecuteQueryFast(sql);
        int expected = db.ExecuteQueryFast(sql).Count;
        Assert.True(expected > 0);
        Assert.Equal(db.ExecuteQuery(sql).Count, expected);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long before = GC.GetAllocatedBytesForCurrentThread();
        int total = 0;
        for (int i = 0; i < measuredOps; i++) total += db.ExecuteQueryFast(sql).Count;
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(expected, total / measuredOps);

        double bytesPerScannedRow = allocated / (double)(measuredOps * rows);
        Assert.True(
            bytesPerScannedRow <= CeilingBytesPerScannedRow,
            $"filtered StructRow scan allocated {bytesPerScannedRow:F1} B per scanned row ({allocated:N0} bytes / {measuredOps * rows:N0} rows); ceiling is {CeilingBytesPerScannedRow:F0} B per scanned row.");
    }
}
