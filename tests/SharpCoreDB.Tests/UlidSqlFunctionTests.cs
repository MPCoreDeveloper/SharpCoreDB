// <copyright file="UlidSqlFunctionTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// ULID SQL functions: <c>ULID()</c>/<c>ULID_NEW()</c>/<c>NEWULID()</c>, <c>ULID_EPOCH(ulid)</c> and
/// <c>ULID_TIMESTAMP(ulid)</c> on both storage layouts and in SELECT/WHERE/ORDER BY/UPDATE.
/// </summary>
public sealed class UlidSqlFunctionTests : IDisposable
{
    private const string KnownUlid = "01ARZ3NDEKTSV4RRFFQ69G5FAV";
    private const string KnownTimestamp = "2016-07-30T23:54:10.259Z";
    private const long KnownEpoch = 1469922850259;

    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_UlidFuncs_{Guid.NewGuid():N}");

    public UlidSqlFunctionTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    private IDatabase Open(bool singleFile) =>
        _factory.Create(Path.Combine(_root, singleFile ? "db.scdb" : "dir"), "pw");

    private static string Text(object? value) => value switch
    {
        null or DBNull => "NULL",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UlidFunctions_ReturnExpectedValues_OnBothStorages(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            foreach (var name in new[] { "ULID()", "ULID_NEW()", "NEWULID()" })
            {
                var value = db.ExecuteQuery($"SELECT {name} AS u").Single()["u"]?.ToString();
                Assert.NotNull(value);
                Assert.Equal(26, value!.Length);
                Assert.True(Ulid.TryParse(value, out var parsed) && parsed is not null);
                var epoch = UlidSqlFunctionsProbe.Epoch(value);
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                Assert.InRange(epoch, now - 60_000, now + 60_000);
            }

            Assert.Equal(
                KnownEpoch.ToString(CultureInfo.InvariantCulture),
                Text(db.ExecuteQuery($"SELECT ULID_EPOCH('{KnownUlid}') AS e").Single()["e"]));
            Assert.Equal(
                KnownTimestamp,
                db.ExecuteQuery($"SELECT ULID_TIMESTAMP('{KnownUlid}') AS t").Single()["t"]?.ToString());
            Assert.Equal("NULL", Text(db.ExecuteQuery("SELECT ULID_EPOCH(NULL) AS e").Single()["e"]));
            Assert.Equal("NULL", Text(db.ExecuteQuery("SELECT ULID_TIMESTAMP('not-a-ulid') AS t").Single()["t"]));
            Assert.Equal("NULL", Text(db.ExecuteQuery("SELECT ULID_EPOCH('short') AS e").Single()["e"]));

            var error = Assert.ThrowsAny<Exception>(() => db.ExecuteQuery("SELECT ULID_EPOCH()"));
            Assert.Contains("wrong number of arguments", error.GetBaseException().Message);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UlidFunctions_WorkOverRowsInWhereOrderUpdateAndInsert(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE events(name TEXT)");
            db.ExecuteSQL("INSERT INTO events VALUES ('a')");
            db.ExecuteSQL("INSERT INTO events VALUES ('b')");

            var stamp = db.ExecuteQuery("SELECT ULID_TIMESTAMP(_rowid) AS t FROM events ORDER BY ULID_EPOCH(_rowid) LIMIT 1")
                .Single()["t"]?.ToString();
            Assert.NotNull(stamp);
            Assert.Equal(24, stamp!.Length);
            Assert.EndsWith("Z", stamp, StringComparison.Ordinal);

            Assert.Equal(["2"], [db.ExecuteQuery("SELECT COUNT(*) AS n FROM events WHERE ULID_EPOCH(_rowid) > 0").Single()["n"]?.ToString() ?? "0"]);
            db.ExecuteSQL("UPDATE events SET name = 'c' WHERE ULID_TIMESTAMP(_rowid) = ULID_TIMESTAMP(_rowid)");
            Assert.Equal(["c", "c"], [.. db.ExecuteQuery("SELECT name FROM events ORDER BY name").Select(r => Text(r["name"]))]);

            db.ExecuteSQL($"INSERT INTO events VALUES ('at ' || ULID_TIMESTAMP('{KnownUlid}'))");
            Assert.Contains(
                $"at {KnownTimestamp}",
                db.ExecuteQuery("SELECT name FROM events").Select(r => r["name"]?.ToString()));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }
}

/// <summary>Reads the embedded epoch for a ULID string without exposing the engine's private helpers.</summary>
internal static class UlidSqlFunctionsProbe
{
    internal static long Epoch(string ulid) => Ulid.Parse(ulid).ToEpoch();
}
