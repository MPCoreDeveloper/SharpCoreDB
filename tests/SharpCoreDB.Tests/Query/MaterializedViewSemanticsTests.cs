// <copyright file="MaterializedViewSemanticsTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Query;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// <c>CREATE MATERIALIZED VIEW</c> is a <b>declared</b> flag, not a performed optimization: the engine stores the
/// definition and re-executes it for every query, there is no cache and there is no <c>REFRESH</c>.
/// <para>
/// These cases pin that semantics so it cannot drift silently in either direction. They are also why the catalogue
/// reports <c>IsMaterialized</c> as declared (see <see cref="ViewInfo.IsMaterialized"/>): the flag used to be stored
/// while a cached snapshot was computed at creation time and then never read, which is worse than either extreme — the
/// CREATE ran the query (and so refused a view over a table that does not exist yet, where SQLite accepts it) and the
/// result was still computed per query.
/// </para>
/// </summary>
public sealed class MaterializedViewSemanticsTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_MatView_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    public MaterializedViewSemanticsTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public static TheoryData<string> Modes => new() { "directory", "single-file" };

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
    public void CreateMaterializedView_SeesRowsInsertedAfterItsCreation(string mode)
    {
        var db = Open(mode);
        db.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT)");
        db.ExecuteSQL("INSERT INTO notes (id, body) VALUES (1, 'first')");
        db.ExecuteSQL("CREATE MATERIALIZED VIEW all_notes AS SELECT id, body FROM notes");
        db.ExecuteSQL("INSERT INTO notes (id, body) VALUES (2, 'second')");

        // No cache: the view is re-executed per query, so the declared flag never makes it stale.
        var ids = db.ExecuteQuery("SELECT id FROM all_notes ORDER BY id").Select(row => Convert.ToInt64(row["id"]));
        Assert.Equal([1L, 2L], ids);

        // The flag itself is still reported — as declared, which is what the DDL said.
        Assert.True(Assert.Single(((IMetadataProvider)db).GetViews(), view => view.Name == "all_notes").IsMaterialized);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void CreateMaterializedView_OverAMissingTable_IsAcceptedAndTheQueryFails(string mode)
    {
        var db = Open(mode);

        // SQLite validates a view when it is used, not when it is declared — and with no cache to fill there is nothing
        // to run at CREATE time. This used to throw "Table missing does not exist".
        db.ExecuteSQL("CREATE MATERIALIZED VIEW later_view AS SELECT id FROM missing_table");

        Assert.Contains(((IMetadataProvider)db).GetViews(), view => view.Name == "later_view");
        Assert.ThrowsAny<Exception>(() => db.ExecuteQuery("SELECT id FROM later_view"));
    }

    private IDatabase Open(string mode)
    {
        var db = mode == "single-file"
            ? _factory.CreateWithOptions(Path.Combine(this._root, $"{Guid.NewGuid():N}.scdb"), "pw", DatabaseOptions.CreateSingleFileDefault())
            : _factory.Create(Path.Combine(this._root, Guid.NewGuid().ToString("N")), "pw");

        this._opened.Add(db);
        return db;
    }
}
