// <copyright file="ViewMetadataTests.cs" company="MPCoreDeveloper">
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
/// Issue #570: SCDMS's object explorer listed tables only, because neither the client metadata contract nor the
/// REST/gRPC schema route reported a view. Views are now catalog objects — <see cref="IMetadataProvider.GetTables"/>
/// reports them with <c>Type = "VIEW"</c>, <see cref="IMetadataProvider.GetColumns"/> answers their columns
/// (derived statically from the projection) and <see cref="IMetadataProvider.GetViews"/> carries the definition.
/// <para>
/// These cases also pin the scoping fix: the view registry used to be a <c>static</c> dictionary, so a view created
/// in one database was listed by every other database in the process — the same view appearing in another tenant's
/// catalog once the schema route started reporting views.
/// </para>
/// </summary>
public sealed class ViewMetadataTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_View570_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    public ViewMetadataTests()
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

    [Fact]
    public void GetTables_AfterCreateView_ListsTheViewWithItsType()
    {
        var db = Open("catalog");
        db.ExecuteSQL("CREATE TABLE employees (id INTEGER PRIMARY KEY, name TEXT, salary INTEGER)");
        db.ExecuteSQL("CREATE VIEW high_earners AS SELECT id, name FROM employees WHERE salary > 75000");

        var table = Assert.Single(((IMetadataProvider)db).GetTables(), candidate => candidate.Name == "high_earners");

        Assert.Equal("VIEW", table.Type);
        Assert.Empty(table.PrimaryKeyColumns);
        Assert.Null(table.RowIdColumn);
    }

    [Fact]
    public void GetColumns_ForAViewWithAliases_ReportsTheProjectedNamesAndBaseTypes()
    {
        var db = Open("aliases");
        db.ExecuteSQL("CREATE TABLE employees (id INTEGER PRIMARY KEY, name TEXT, salary INTEGER)");
        db.ExecuteSQL("CREATE VIEW payroll AS SELECT id, name AS who, salary * 2 AS doubled FROM employees");

        var columns = ((IMetadataProvider)db).GetColumns("payroll");

        Assert.Equal(new[] { "id", "who", "doubled" }, columns.Select(column => column.Name));
        Assert.Equal(new[] { "Integer", "String", "String" }, columns.Select(column => column.DataType));
        Assert.Equal(new[] { 0, 1, 2 }, columns.Select(column => column.Ordinal));
    }

    [Fact]
    public void GetColumns_ForAStarView_ExpandsTheBaseTableColumns()
    {
        var db = Open("star");
        db.ExecuteSQL("CREATE TABLE employees (id INTEGER PRIMARY KEY, name TEXT)");
        db.ExecuteSQL("CREATE VIEW everyone AS SELECT * FROM employees");

        var columns = ((IMetadataProvider)db).GetColumns("everyone");

        Assert.Equal(new[] { "id", "name" }, columns.Select(column => column.Name));
        Assert.Equal("Integer", columns[0].DataType);
    }

    [Fact]
    public void GetViews_ReportsTheDefinitionAndTheMaterializationFlag()
    {
        var db = Open("definitions");
        db.ExecuteSQL("CREATE TABLE employees (id INTEGER PRIMARY KEY, salary INTEGER)");
        db.ExecuteSQL("CREATE VIEW high_earners AS SELECT id FROM employees WHERE salary > 75000");
        db.ExecuteSQL("CREATE MATERIALIZED VIEW all_earners AS SELECT id FROM employees");

        var views = ((IMetadataProvider)db).GetViews();

        var plain = Assert.Single(views, view => view.Name == "high_earners");
        Assert.Contains("WHERE salary > 75000", plain.Definition, StringComparison.Ordinal);
        Assert.False(plain.IsMaterialized);
        Assert.Equal(new[] { "id" }, plain.Columns.Select(column => column.Name));

        Assert.True(Assert.Single(views, view => view.Name == "all_earners").IsMaterialized);
    }

    [Fact]
    public void GetTables_ForASecondDatabase_DoesNotListTheFirstDatabasesViews()
    {
        var first = Open("tenant_a");
        first.ExecuteSQL("CREATE TABLE employees (id INTEGER PRIMARY KEY)");
        first.ExecuteSQL("CREATE VIEW tenant_a_view AS SELECT id FROM employees");

        var second = Open("tenant_b");
        second.ExecuteSQL("CREATE TABLE employees (id INTEGER PRIMARY KEY)");

        Assert.Empty(((IMetadataProvider)second).GetViews());
        Assert.DoesNotContain(((IMetadataProvider)second).GetTables(), table => table.Name == "tenant_a_view");
    }

    [Fact]
    public void InformationSchemaColumns_ListsTheSameColumnsTheMetadataContractReports()
    {
        var db = Open("information_schema");
        db.ExecuteSQL("CREATE TABLE employees (id INTEGER PRIMARY KEY, name TEXT)");
        db.ExecuteSQL("CREATE VIEW roster AS SELECT id, name AS who FROM employees");

        var rows = db.ExecuteQuery("SELECT column_name, data_type FROM information_schema.columns WHERE table_name = 'roster'");

        Assert.Equal(new[] { "id", "who" }, rows.Select(row => Convert.ToString(row["column_name"])));
        Assert.Equal(
            new[] { "id", "who" },
            ((IMetadataProvider)db).GetColumns("roster").Select(column => column.Name));
    }

    private IDatabase Open(string name)
    {
        var db = this._factory.Create(Path.Combine(this._root, name), "pw");
        this._opened.Add(db);
        return db;
    }
}
