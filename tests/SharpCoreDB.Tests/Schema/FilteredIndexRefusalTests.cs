// <copyright file="FilteredIndexRefusalTests.cs" company="MPCoreDeveloper">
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
/// Filtered indexes (issue #936): <c>CREATE [UNIQUE] INDEX … WHERE &lt;pred&gt;</c> used to be accepted with the
/// <c>WHERE</c> clause thrown away — the definition registered was an unfiltered index, so a filtered
/// <c>UNIQUE</c> index enforced uniqueness on rows SQL Server/SQLite exclude (the second NULL email was refused)
/// and <c>CREATE INDEX … WHERE</c> indexed every row while <c>PRAGMA index_list</c> reported <c>partial = 1</c>.
/// <para>
/// The statement is refused now, on every layout and under every dialect profile, and nothing is registered: this
/// class is the permanent regression guard for that refusal.
/// </para>
/// </summary>
public sealed class FilteredIndexRefusalTests : IDisposable
{
    private const string NotSupported = "Filtered indexes are not supported";

    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_FilteredIndex_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    public FilteredIndexRefusalTests()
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
    public void CreateUniqueIndex_WithWhereClause_IsRefusedAndRegistersNoIndex(string mode)
    {
        var db = Open(mode, Path.Combine(this._root, "unique_" + mode));
        CreateUsers(db);

        // The lie this issue is about: the filter was dropped and uniqueness applied to every row.
        var ex = Assert.Throws<InvalidOperationException>(() =>
            db.ExecuteSQL("CREATE UNIQUE INDEX ux_users_email ON users(email) WHERE email IS NOT NULL"));

        Assert.Contains(NotSupported, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ux_users_email", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(db.ExecuteQuery(
            "SELECT index_name FROM information_schema.indexes WHERE table_name = 'users' AND index_name = 'ux_users_email'"));

        // With the index refused, two NULL emails are ordinary rows — a filtered unique index would have allowed them too.
        db.ExecuteSQL("INSERT INTO users (id, email) VALUES (1, NULL), (2, NULL)");
        Assert.Equal(3, db.ExecuteQuery("SELECT id FROM users").Count);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void CreateIndex_WithWhereClause_IsRefusedAndLeavesNothingBehindAfterAReopen(string mode)
    {
        var path = Path.Combine(this._root, "plain_" + mode);
        var db = Open(mode, path);
        CreateUsers(db);

        var ex = Assert.Throws<InvalidOperationException>(() =>
            db.ExecuteSQL("CREATE INDEX ix_users_email ON users(email) WHERE email IS NOT NULL"));

        Assert.Contains(NotSupported, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ix_users_email", ex.Message, StringComparison.OrdinalIgnoreCase);
        db.Flush();
        (db as IDisposable)?.Dispose();
        this._opened.Remove(db);

        var reopened = Open(mode, path);
        Assert.Empty(reopened.ExecuteQuery(
            "SELECT index_name FROM information_schema.indexes WHERE table_name = 'users' AND index_name = 'ix_users_email'"));
        Assert.Empty(reopened.ExecuteQuery("PRAGMA index_list(users)").FindAll(
            static row => string.Equals(Convert.ToString(row["name"]), "ix_users_email", StringComparison.OrdinalIgnoreCase)));
    }

    [Theory]
    [InlineData(SqlDialectKind.Native)]
    [InlineData(SqlDialectKind.Sqlite)]
    [InlineData(SqlDialectKind.TSql)]
    public void CreateIndex_WithWhereClause_IsRefusedUnderEveryDialectProfile(SqlDialectKind dialect)
    {
        using var host = new DialectProfileTestHost("SCDB_FilteredIndexDialect", "fidx");
        foreach (bool singleFile in new[] { false, true })
        {
            var db = host.Open(dialect, singleFile);
            try
            {
                db.ExecuteSQL("CREATE TABLE [users] ([id] INTEGER, [email] TEXT)");
                var ex = Assert.Throws<InvalidOperationException>(() =>
                    db.ExecuteSQL("CREATE UNIQUE INDEX [ux_users_email] ON [users]([email]) WHERE [email] IS NOT NULL"));

                Assert.Contains(NotSupported, ex.Message, StringComparison.OrdinalIgnoreCase);
                Assert.Empty(db.ExecuteQuery(
                    "SELECT index_name FROM information_schema.indexes WHERE index_name = 'ux_users_email'"));
            }
            finally
            {
                (db as IDisposable)?.Dispose();
            }
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void PragmaIndexList_ReportsALegacyDefinitionWithWhereAsNotPartial(string mode)
    {
        // A definition registered before the refusal (its stored SQL carries WHERE) is loaded from the catalogue and
        // its filter is not honoured — PRAGMA index_list must not claim a partial index that does not exist.
        var db = Open(mode, Path.Combine(this._root, "legacy_" + mode));
        CreateUsers(db);
        Assert.True(db.TryGetTable("users", out var table));
        table.RegisterIndexDefinition(new PersistedIndexDto
        {
            Name = "ix_legacy",
            Columns = ["email"],
            Kind = PersistedIndexDto.HashKind,
            Sql = "CREATE INDEX ix_legacy ON users(email) WHERE email IS NOT NULL",
        });

        var row = Assert.Single(db.ExecuteQuery("PRAGMA index_list(users)").FindAll(
            static row => string.Equals(Convert.ToString(row["name"]), "ix_legacy", StringComparison.OrdinalIgnoreCase)));

        Assert.Equal("0", Convert.ToString(row["partial"]));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void CreateIndex_WithoutWhereClause_IsStillAcceptedBesideARefusedOne(string mode)
    {
        // The guard against over-refusing: the shared trailing-clause reader still reads USING / INCLUDE.
        var db = Open(mode, Path.Combine(this._root, "ok_" + mode));
        CreateUsers(db);

        Assert.Throws<InvalidOperationException>(() =>
            db.ExecuteSQL("CREATE INDEX ix_refused ON users(email) WHERE email IS NOT NULL"));
        db.ExecuteSQL("CREATE NONCLUSTERED INDEX ix_users_email ON users(email) INCLUDE (id)");

        var row = Assert.Single(db.ExecuteQuery(
            "SELECT included_columns FROM information_schema.indexes WHERE table_name = 'users' AND index_name = 'ix_users_email'"));
        Assert.Equal("id", Convert.ToString(row["included_columns"]));
    }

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

