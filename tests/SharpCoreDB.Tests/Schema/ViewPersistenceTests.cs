// <copyright file="ViewPersistenceTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Schema;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// A view is a catalog object, so it has to survive the reopen a client's metadata route performs on every call.
/// <para>
/// Up to 2.3.7 the registry lived only in the <c>SqlParser</c> instance (<see cref="SharpCoreDB.Services.SqlParser"/>):
/// <c>CREATE VIEW</c> was visible to the session that issued it and gone for the next handle, so a studio's object
/// explorer listed the view once and never again. The registry is now persisted with the schema — in the metadata
/// document for directory storage, in the database catalog block for single-file storage — and re-seeded into the
/// parser lazily, so a read-only metadata handle pays nothing for it.
/// </para>
/// </summary>
public sealed class ViewPersistenceTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_ViewPersist_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    public ViewPersistenceTests()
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
    public void Reopen_GetViews_StillReportsTheDefinitionAndTheMaterializationFlag(string mode)
    {
        var path = Path.Combine(this._root, "views_" + mode);
        CreateAndClose(mode, path);

        var reopened = Open(mode, path);
        var views = ((IMetadataProvider)reopened).GetViews();

        var plain = Assert.Single(views, view => view.Name == "high_earners");
        Assert.Contains("WHERE salary > 75000", plain.Definition, StringComparison.Ordinal);
        Assert.False(plain.IsMaterialized);
        Assert.Equal(new[] { "id", "name" }, plain.Columns.Select(column => column.Name));

        Assert.True(Assert.Single(views, view => view.Name == "all_earners").IsMaterialized);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Reopen_SelectFromAView_ReturnsTheRows(string mode)
    {
        var path = Path.Combine(this._root, "select_" + mode);
        CreateAndClose(mode, path);

        var reopened = Open(mode, path);
        var rows = reopened.ExecuteQuery("SELECT name FROM high_earners ORDER BY name");

        Assert.Equal(new[] { "Ann", "Cid" }, rows.Select(row => Convert.ToString(row["name"])));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Reopen_InfoSchemaAndSqliteMaster_ListTheView(string mode)
    {
        var path = Path.Combine(this._root, "catalog_" + mode);
        CreateAndClose(mode, path);

        var reopened = Open(mode, path);

        Assert.Contains(((IMetadataProvider)reopened).GetTables(), table => table.Name == "high_earners" && table.Type == "VIEW");

        var master = reopened.ExecuteQuery("SELECT type, name FROM sqlite_master WHERE name = 'high_earners'");
        var masterRow = Assert.Single(master);
        Assert.Equal("view", Convert.ToString(masterRow["type"]));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Reopen_ColumnsOfAView_AreStillDerivedFromItsProjection(string mode)
    {
        var path = Path.Combine(this._root, "columns_" + mode);
        CreateAndClose(mode, path);

        var reopened = Open(mode, path);
        var columns = ((IMetadataProvider)reopened).GetColumns("high_earners");

        Assert.Equal(new[] { "id", "name" }, columns.Select(column => column.Name));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void DropView_ThenReopen_IsGone(string mode)
    {
        var path = Path.Combine(this._root, "drop_" + mode);
        CreateAndClose(mode, path);

        var dropped = Open(mode, path);
        dropped.ExecuteSQL("DROP VIEW high_earners");
        (dropped as IDisposable)?.Dispose();

        var reopened = Open(mode, path);

        Assert.DoesNotContain(((IMetadataProvider)reopened).GetViews(), view => view.Name == "high_earners");
        Assert.ThrowsAny<Exception>(() => reopened.ExecuteQuery("SELECT name FROM high_earners"));
        Assert.Contains(((IMetadataProvider)reopened).GetViews(), view => view.Name == "all_earners");
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Reopen_ViewWhoseBaseTableWasDropped_IsStillListedAndTheQueryFails(string mode)
    {
        var path = Path.Combine(this._root, "basetable_" + mode);
        CreateAndClose(mode, path);

        var dropped = Open(mode, path);
        dropped.ExecuteSQL("DROP TABLE employees");
        (dropped as IDisposable)?.Dispose();

        var reopened = Open(mode, path);

        // SQLite keeps the view and fails the query; the catalog must not silently forget it.
        Assert.Contains(((IMetadataProvider)reopened).GetViews(), view => view.Name == "high_earners");
        Assert.ThrowsAny<Exception>(() => reopened.ExecuteQuery("SELECT name FROM high_earners"));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Reopen_SecondDatabase_DoesNotListTheFirstDatabasesViews(string mode)
    {
        var firstPath = Path.Combine(this._root, "tenant_a_" + mode);
        CreateAndClose(mode, firstPath);

        var second = Open(mode, Path.Combine(this._root, "tenant_b_" + mode));
        second.ExecuteSQL("CREATE TABLE employees (id INTEGER PRIMARY KEY, salary INTEGER)");

        Assert.Empty(((IMetadataProvider)second).GetViews());
        Assert.DoesNotContain(((IMetadataProvider)second).GetTables(), table => table.Name == "high_earners");
    }

    [Fact]
    public void Vacuum_ThenReopen_KeepsTheViews()
    {
        var path = Path.Combine(this._root, "vacuum_single-file");
        CreateAndClose("single-file", path);

        var vacuumed = Open("single-file", path);
        vacuumed.ExecuteSQL("VACUUM");
        vacuumed.Flush();
        (vacuumed as IDisposable)?.Dispose();

        var reopened = Open("single-file", path);
        Assert.Equal(2, ((IMetadataProvider)reopened).GetViews().Count);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void ReadOnlyReopen_StillReportsTheViewsAndRejectsWrites(string mode)
    {
        var path = Path.Combine(this._root, "readonly_" + mode);
        CreateAndClose(mode, path);

        var readOnly = Open(mode, path, isReadOnly: true);

        Assert.Equal(2, ((IMetadataProvider)readOnly).GetViews().Count);
        Assert.Contains("WHERE salary > 75000", ((IMetadataProvider)readOnly).GetViews().Single(v => v.Name == "high_earners").Definition, StringComparison.Ordinal);

        // Restoring a catalog is not DDL, so the handle still refuses DDL.
        Assert.ThrowsAny<Exception>(() => readOnly.ExecuteSQL("CREATE VIEW other_view AS SELECT id FROM employees"));
    }

    private void CreateAndClose(string mode, string path)
    {
        var db = Open(mode, path);
        db.ExecuteSQL("CREATE TABLE employees (id INTEGER PRIMARY KEY, name TEXT, salary INTEGER)");
        db.ExecuteSQL("INSERT INTO employees (id, name, salary) VALUES (1, 'Ann', 80000)");
        db.ExecuteSQL("INSERT INTO employees (id, name, salary) VALUES (2, 'Bob', 50000)");
        db.ExecuteSQL("INSERT INTO employees (id, name, salary) VALUES (3, 'Cid', 90000)");
        db.ExecuteSQL("CREATE VIEW high_earners AS SELECT id, name FROM employees WHERE salary > 75000");
        db.ExecuteSQL("CREATE MATERIALIZED VIEW all_earners AS SELECT id FROM employees");
        db.Flush();
        (db as IDisposable)?.Dispose();
        this._opened.Remove(db);
    }

    private IDatabase Open(string mode, string path, bool isReadOnly = false)
    {
        IDatabase db;
        if (mode == "single-file")
        {
            var options = DatabaseOptions.CreateSingleFileDefault();
            options.IsReadOnly = isReadOnly;
            db = _factory.CreateWithOptions(path, "pw", options);
        }
        else
        {
            db = _factory.Create(path, "pw", isReadOnly);
        }

        this._opened.Add(db);
        return db;
    }
}
