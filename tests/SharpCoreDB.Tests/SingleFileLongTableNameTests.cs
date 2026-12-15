// <copyright file="SingleFileLongTableNameTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Storage.Scdb;
using Xunit;

/// <summary>
/// Regression for <c>ArgumentException: Block name too long: 37 &gt; 31</c>. A block name lives in the fixed 32-byte
/// <c>Name</c> field of <see cref="BlockEntry"/>, and <c>table:{table}:{suffix}</c> reaches that limit at a 17
/// character table name. The server's own tenant catalog creates <c>tenant_lifecycle_events</c> (23), so every
/// single-file database failed at the first flush — the startup DDL was accepted and the registry could not be
/// serialised. Long names are now shortened deterministically by <see cref="BlockNames"/>, which leaves every name
/// that fits byte-for-byte unchanged.
/// </summary>
public sealed class SingleFileLongTableNameTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dir;
    private readonly string _path;

    public SingleFileLongTableNameTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dir = Path.Combine(Path.GetTempPath(), $"SCDB_SingleFileLongNames_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        _path = Path.Combine(_dir, "db.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public async Task CreateTable_TenantCatalogTableName_IsHostedAndSurvivesTwoReopens()
    {
        const string create = "CREATE TABLE tenant_lifecycle_events (tenant_id TEXT, event TEXT, at TEXT)";

        await using (var db = _factory.Create(_path, "pw"))
        {
            db.ExecuteSQL(create);
            db.ExecuteSQL("INSERT INTO tenant_lifecycle_events VALUES ('t1', 'created', '2026-12-15')");
            db.ForceSave();
        }

        // The first reopen loads the persisted block registry; the second proves the registry re-wrote cleanly.
        for (var round = 1; round <= 2; round++)
        {
            await using var db = _factory.Create(_path, "pw");
            var rows = db.ExecuteQuery(
                "SELECT tenant_id, event FROM tenant_lifecycle_events",
                new Dictionary<string, object?>());

            Assert.Single(rows);
            Assert.Equal("t1", Convert.ToString(rows[0]["tenant_id"]));
            Assert.Equal("created", Convert.ToString(rows[0]["event"]));
        }
    }

    [Fact]
    public async Task CreateTable_TwoLongNamesSharingAPrefix_StayDistinct()
    {
        await using (var db = _factory.Create(_path, "pw"))
        {
            db.ExecuteSQL("CREATE TABLE tenant_lifecycle_events (id INTEGER, marker TEXT)");
            db.ExecuteSQL("CREATE TABLE tenant_lifecycle_events_archive (id INTEGER, marker TEXT)");
            db.ExecuteSQL("INSERT INTO tenant_lifecycle_events VALUES (1, 'live')");
            db.ExecuteSQL("INSERT INTO tenant_lifecycle_events_archive VALUES (2, 'archived')");
            db.ForceSave();
        }

        await using var reopened = _factory.Create(_path, "pw");

        var live = reopened.ExecuteQuery("SELECT marker FROM tenant_lifecycle_events", new Dictionary<string, object?>());
        var archived = reopened.ExecuteQuery("SELECT marker FROM tenant_lifecycle_events_archive", new Dictionary<string, object?>());

        Assert.Equal("live", Convert.ToString(Assert.Single(live)["marker"]));
        Assert.Equal("archived", Convert.ToString(Assert.Single(archived)["marker"]));
    }

    [Fact]
    public async Task RenameTable_LongName_KeepsRows()
    {
        await using (var db = _factory.Create(_path, "pw"))
        {
            db.ExecuteSQL("CREATE TABLE tenant_lifecycle_events (id INTEGER, marker TEXT)");
            db.ExecuteSQL("INSERT INTO tenant_lifecycle_events VALUES (1, 'kept')");
            db.ForceSave();
            db.ExecuteSQL("ALTER TABLE tenant_lifecycle_events RENAME TO tenant_lifecycle_events_v2");
            db.ForceSave();
        }

        await using var reopened = _factory.Create(_path, "pw");
        var rows = reopened.ExecuteQuery(
            "SELECT marker FROM tenant_lifecycle_events_v2",
            new Dictionary<string, object?>());

        Assert.Equal("kept", Convert.ToString(Assert.Single(rows)["marker"]));
    }

    [Theory]
    [InlineData("users", "data")]
    [InlineData("users", "overflow")]
    [InlineData("users", "columns")]
    [InlineData("users", "indexes")]
    public void BlockNames_ShortTableName_KeepsTheLegacyForm(string tableName, string suffix)
    {
        Assert.Equal($"table:{tableName}:{suffix}", BlockNames.Table(tableName, suffix));
    }

    [Theory]
    [InlineData("tenant_lifecycle_events", "data")]
    [InlineData("tenant_lifecycle_events", "overflow")]
    [InlineData("tenant_lifecycle_events", "columns")]
    [InlineData("tenant_lifecycle_events", "indexes")]
    public void BlockNames_LongTableName_FitsTheOnDiskLimit(string tableName, string suffix)
    {
        var name = BlockNames.Table(tableName, suffix);

        Assert.True(
            name.Length <= BlockEntry.MAX_NAME_LENGTH,
            $"'{name}' is {name.Length} characters, the limit is {BlockEntry.MAX_NAME_LENGTH}");
        Assert.StartsWith(BlockNames.TablePrefix, name, StringComparison.Ordinal);
        Assert.EndsWith($":{suffix}", name, StringComparison.Ordinal);
    }

    [Fact]
    public void BlockNames_LongTableName_IsStableAndDistinctPerTableAndSuffix()
    {
        var first = BlockNames.Table("tenant_lifecycle_events", "columns");
        var again = BlockNames.Table("tenant_lifecycle_events", "columns");
        var otherTable = BlockNames.Table("tenant_lifecycle_events_archive", "columns");
        var otherSuffix = BlockNames.Table("tenant_lifecycle_events", "indexes");

        Assert.Equal(first, again);
        Assert.NotEqual(first, otherTable);
        Assert.NotEqual(first, otherSuffix);
    }

    [Fact]
    public void BlockNames_LongVectorArtifact_FitsTheOnDiskLimit()
    {
        var name = BlockNames.VectorArtifact("tenant_lifecycle_events", "embedding_vector_column");

        Assert.True(name.Length <= BlockEntry.MAX_NAME_LENGTH, $"'{name}' is {name.Length} characters");
        Assert.StartsWith(BlockNames.VectorArtifactPrefix, name, StringComparison.Ordinal);
    }
}
