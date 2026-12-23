// <copyright file="IdentityAlwaysWriteTests.cs" company="MPCoreDeveloper">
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
/// A <c>GENERATED ALWAYS AS IDENTITY</c> column follows PostgreSQL's rule: an INSERT may not give it a value unless it
/// says <c>OVERRIDING SYSTEM VALUE</c>, and an UPDATE may not assign it. Every explicit value was stored, and
/// <c>OVERRIDING …</c> was read past as noise. A <c>BY DEFAULT</c> identity column still takes any value. Runs on
/// directory and single-file storage; the logical copy behind backup keeps the source's identity values.
/// </summary>
public sealed class IdentityAlwaysWriteTests : IDisposable
{
    private const string Ddl = "CREATE TABLE ia (id INTEGER GENERATED ALWAYS AS IDENTITY PRIMARY KEY, v TEXT)";
    private const string InsertRefused =
        "cannot insert a non-DEFAULT value into column \"id\": it is an identity column defined as GENERATED ALWAYS (use OVERRIDING SYSTEM VALUE to override)";
    private const string UpdateRefused =
        "column \"id\" can only be updated to DEFAULT: it is an identity column defined as GENERATED ALWAYS";

    private readonly ServiceProvider _provider;
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_IdentityAlways_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    public IdentityAlwaysWriteTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _provider = services.BuildServiceProvider();
        _factory = _provider.GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public static TheoryData<bool> Layouts => new() { false, true };

    public void Dispose()
    {
        foreach (var db in _opened)
        {
            (db as IDisposable)?.Dispose();
        }

        _provider.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A file still held by the OS is left to the temp folder's own cleanup.
        }
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void Insert_NamingTheColumn_IsRefused_AndNothingIsWritten(bool singleFile)
    {
        var db = Seeded(singleFile, "insert");

        Assert.Equal(InsertRefused, Refusal(() => db.ExecuteSQL("INSERT INTO ia (id, v) VALUES (50, 'b')")));
        Assert.Equal(InsertRefused, Refusal(() => db.ExecuteSQL("INSERT INTO ia (v, id) SELECT 'c', 51")));
        Assert.Equal(InsertRefused, Refusal(() => db.ExecuteSQL(
            "INSERT INTO ia (id, v) VALUES (@id, @v)", new Dictionary<string, object?> { ["@id"] = 52, ["@v"] = "d" })));
        Assert.Equal(InsertRefused, Refusal(() => db.ExecuteBatchSQL(["INSERT INTO ia (id, v) VALUES (53, 'e')"])));

        Assert.Equal(["1|a"], Rows(db));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void Insert_WithoutAColumnList_IsRefusedWhenAValueReachesTheColumn(bool singleFile)
    {
        var db = Seeded(singleFile, "implicit");
        Assert.Equal(InsertRefused, Refusal(() => db.ExecuteSQL("INSERT INTO ia VALUES (60, 'f')")));

        // A value list that stops before the identity column leaves it to generate, as PostgreSQL fills the rest.
        db.ExecuteSQL("CREATE TABLE tail (v TEXT, id INTEGER GENERATED ALWAYS AS IDENTITY)");
        db.ExecuteSQL("INSERT INTO tail VALUES ('x')");
        Assert.Equal(["x|1"], [.. db.ExecuteQuery("SELECT v, id FROM tail").Select(static r => $"{r["v"]}|{r["id"]}")]);
        Assert.Equal(InsertRefused, Refusal(() => db.ExecuteSQL("INSERT INTO tail VALUES ('y', 9)")));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void Insert_OfNull_GeneratesTheValue(bool singleFile)
    {
        // There is no DEFAULT inside VALUES, so NULL is how a positional row asks for the generated key.
        var db = Seeded(singleFile, "nullkey");
        db.ExecuteSQL("INSERT INTO ia VALUES (NULL, 'b')");
        db.ExecuteSQL("INSERT INTO ia (id, v) VALUES (NULL, 'c')");

        Assert.Equal(["1|a", "2|b", "3|c"], Rows(db));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void OverridingSystemValue_StoresTheGivenValue_AndSurvivesAReopen(bool singleFile)
    {
        var db = Seeded(singleFile, "overriding");
        db.ExecuteSQL("INSERT INTO ia (id, v) OVERRIDING SYSTEM VALUE VALUES (60, 'c')");
        db.ExecuteSQL("INSERT INTO ia OVERRIDING SYSTEM VALUE VALUES (61, 'd')");
        Assert.Equal(["1|a", "60|c", "61|d"], Rows(db));

        Close(db);
        var reopened = Open(singleFile, "overriding");
        Assert.Equal(["1|a", "60|c", "61|d"], Rows(reopened));
        Assert.Equal(InsertRefused, Refusal(() => reopened.ExecuteSQL("INSERT INTO ia (id, v) VALUES (70, 'e')")));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void OverridingUserValue_IsRefusedAsUnsupported(bool singleFile)
    {
        var db = Seeded(singleFile, "user");

        // It asks for the given identity values to be ignored; reading past it stored them instead.
        Assert.Throws<NotSupportedException>(() => db.ExecuteSQL("INSERT INTO ia (id, v) OVERRIDING USER VALUE VALUES (80, 'g')"));
        Assert.Equal(["1|a"], Rows(db));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void Update_AssigningTheColumn_IsRefused(bool singleFile)
    {
        var db = Seeded(singleFile, "update");

        Assert.Equal(UpdateRefused, Refusal(() => db.ExecuteSQL("UPDATE ia SET id = 70 WHERE v = 'a'")));
        Assert.Equal(UpdateRefused, Refusal(() => db.ExecuteSQL("UPDATE ia SET v = 'z', id = id + 1")));
        Assert.Equal(UpdateRefused, Refusal(() => db.ExecuteBatchSQL(["UPDATE ia SET id = 71 WHERE v = 'a'"])));
        Assert.Equal(UpdateRefused, Refusal(() => db.ExecuteSQL(
            "INSERT INTO ia (v) VALUES ('a') ON CONFLICT (id) DO UPDATE SET id = 72")));

        db.ExecuteSQL("UPDATE ia SET v = 'b' WHERE id = 1");
        Assert.Equal(["1|b"], Rows(db));
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void ByDefaultIdentity_TakesAnExplicitValue(bool singleFile)
    {
        var db = Open(singleFile, "bydefault");
        db.ExecuteSQL("CREATE TABLE ib (id INTEGER GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY, v TEXT)");
        db.ExecuteSQL("INSERT INTO ib (id, v) VALUES (50, 'b')");
        db.ExecuteSQL("UPDATE ib SET id = 51 WHERE v = 'b'");

        Assert.Equal(["51|b"], [.. db.ExecuteQuery("SELECT id, v FROM ib").Select(static r => $"{r["id"]}|{r["v"]}")]);
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void Backup_KeepsTheIdentityValues(bool singleFile)
    {
        var db = Seeded(singleFile, "backup");
        db.ExecuteSQL("INSERT INTO ia (id, v) OVERRIDING SYSTEM VALUE VALUES (40, 'b')");

        // The logical copy names the identity column; without OVERRIDING SYSTEM VALUE every row would be refused.
        var backupPath = Path.Combine(_root, singleFile ? "backup_copy.scdb" : "backup_copy");
        var backup = _factory.CreateBackup(db, backupPath, "pw2");
        Assert.True(backup.Success, backup.ErrorMessage);

        var restored = singleFile
            ? _factory.CreateWithOptions(backupPath, "pw2", DatabaseOptions.CreateSingleFileDefault())
            : _factory.Create(backupPath, "pw2");
        _opened.Add(restored);
        Assert.Equal(["1|a", "40|b"], Rows(restored));
        Assert.Equal(InsertRefused, Refusal(() => restored.ExecuteSQL("INSERT INTO ia (id, v) VALUES (90, 'c')")));
    }

    private static string Refusal(Action write) => Assert.Throws<InvalidOperationException>(write).Message;

    private static string[] Rows(IDatabase db) =>
        [.. db.ExecuteQuery("SELECT id, v FROM ia ORDER BY id").Select(static r =>
            $"{Convert.ToString(r["id"], CultureInfo.InvariantCulture)}|{r["v"]}")];

    private IDatabase Seeded(bool singleFile, string name)
    {
        var db = Open(singleFile, name);
        db.ExecuteSQL(Ddl);
        db.ExecuteSQL("INSERT INTO ia (v) VALUES ('a')");
        return db;
    }

    private void Close(IDatabase db)
    {
        _opened.Remove(db);
        (db as IDisposable)?.Dispose();
    }

    private IDatabase Open(bool singleFile, string name)
    {
        var db = singleFile
            ? _factory.CreateWithOptions(Path.Combine(_root, $"{name}.scdb"), "pw", DatabaseOptions.CreateSingleFileDefault())
            : _factory.Create(Path.Combine(_root, name), "pw");
        _opened.Add(db);
        return db;
    }
}
