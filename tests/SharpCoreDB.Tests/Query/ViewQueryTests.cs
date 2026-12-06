// <copyright file="ViewQueryTests.cs" company="MPCoreDeveloper">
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
/// Issue #580, gap 1: a view could be created and described (since #570) but not queried —
/// <c>SELECT … FROM &lt;view&gt;</c> answered <c>Table &lt;view&gt; does not exist</c> in both storage modes. A view is a
/// <c>FROM</c>-level alias for its defining SELECT, so the engine now expands it as a derived table. Views live in the
/// parser's in-memory registry (they do not survive a reopen yet), so the view and the query run in one session here.
/// </summary>
public sealed class ViewQueryTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_View580_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    public ViewQueryTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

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
    [InlineData("directory")]
    [InlineData("single-file")]
    public void Select_FromAView_ReturnsTheUnderlyingRows(string mode)
    {
        var db = Open(mode);
        db.ExecuteSQL("CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT)");
        db.ExecuteSQL("INSERT INTO users VALUES (1, 'Ann')");
        db.ExecuteSQL("INSERT INTO users VALUES (2, 'Bob')");
        db.ExecuteSQL("CREATE VIEW v_users AS SELECT id, name FROM users");

        Assert.Equal(["Ann", "Bob"], Names(db, "SELECT name FROM v_users ORDER BY name"));
        Assert.Equal(["Bob"], Names(db, "SELECT name FROM v_users WHERE id = 2 ORDER BY name"));
    }

    private static string[] Names(IDatabase db, string sql) =>
        [.. db.ExecuteQuery(sql).Select(row => Convert.ToString(row["name"]))];

    private IDatabase Open(string mode)
    {
        var db = mode == "single-file"
            ? this._factory.CreateWithOptions(Path.Combine(this._root, "view.scdb"), "pw", DatabaseOptions.CreateSingleFileDefault())
            : this._factory.Create(Path.Combine(this._root, "view_dir"), "pw");

        this._opened.Add(db);
        return db;
    }
}