// <copyright file="ViewMissingColumnTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Query;

using System;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// Selecting a column a view does not project is refused, as SQLite refuses it — instead of returning a blank value per row.
/// <para>
/// A view is expanded as a derived table, so the projection runs over rows that only carry the view's own columns. A name
/// that is not among them used to be projected as <c>null</c>: the query "succeeded" and every row was empty in a column
/// that does not exist, which is the kind of quiet wrong answer a studio cannot diagnose. SQLite answers
/// <c>no such column: body</c> and so does this now.
/// </para>
/// </summary>
public sealed class ViewMissingColumnTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_ViewColumn_{Guid.NewGuid():N}");

    public ViewMissingColumnTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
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
    public void Select_FromAView_UnknownColumn_IsRefused(string mode)
    {
        var database = _factory.Create(Path.Combine(_root, mode), "pw");
        try
        {
            database.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT)");
            database.ExecuteSQL("INSERT INTO notes (id, body) VALUES (1, 'first')");
            database.ExecuteSQL("CREATE VIEW note_ids AS SELECT id FROM notes");

            // The view does not project `body`; asking for it must fail, not hand back a blank column.
            var failure = Assert.ThrowsAny<Exception>(() => database.ExecuteQuery("SELECT body FROM note_ids"));
            Assert.Contains("no such column", failure.Message, StringComparison.OrdinalIgnoreCase);

            // The column the view does project still works.
            Assert.Single(database.ExecuteQuery("SELECT id FROM note_ids"));
        }
        finally
        {
            (database as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void Select_FromATable_UnknownColumn_IsRefused(string mode)
    {
        var database = _factory.Create(Path.Combine(_root, mode + "-table"), "pw");
        try
        {
            database.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT)");
            database.ExecuteSQL("INSERT INTO notes (id, body) VALUES (1, 'first')");

            // The same rule on a plain table, where the engine does know the schema (SQLite refuses it there too).
            var failure = Assert.ThrowsAny<Exception>(() => database.ExecuteQuery("SELECT missing FROM notes"));
            Assert.Contains("no such column", failure.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            (database as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void Select_ALiteral_ProjectsTheLiteral(string mode)
    {
        var database = _factory.Create(Path.Combine(_root, mode + "-literal"), "pw");
        try
        {
            database.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT)");
            database.ExecuteSQL("INSERT INTO notes (id, body) VALUES (1, 'first')");

            // A literal is a value, not a column: EF Core projects `1` for an EXISTS check, and treating it as a column
            // name made the "no such column" rule refuse the query as `no such column: 1`.
            var constant = Assert.Single(database.ExecuteQuery("SELECT 1 AS one FROM notes"));
            Assert.Equal(1L, Convert.ToInt64(constant["one"]));

            var nothing = Assert.Single(database.ExecuteQuery("SELECT NULL AS n FROM notes"));
            Assert.True(nothing["n"] is null or DBNull);

            var text = Assert.Single(database.ExecuteQuery("SELECT 'x' AS t FROM notes"));
            Assert.Equal("x", Convert.ToString(text["t"], System.Globalization.CultureInfo.InvariantCulture));
        }
        finally
        {
            (database as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void Select_AQualifiedColumnTheRowDoesNotCarry_IsRefused(string mode)
    {
        var database = _factory.Create(Path.Combine(_root, mode + "-qualified"), "pw");
        try
        {
            database.ExecuteSQL("CREATE TABLE companies (id INTEGER PRIMARY KEY, name TEXT)");
            database.ExecuteSQL("INSERT INTO companies (id, name) VALUES (1, 'Acme')");

            // A derived table re-qualifies its own output, so `v.id` is an exact key and `v.company_id` names nothing: the
            // row is authoritative and SQLite's refusal applies to the qualified form too.
            var failure = Assert.ThrowsAny<Exception>(() =>
                database.ExecuteQuery("SELECT v.company_id FROM (SELECT c.id, c.name FROM companies c) v"));

            Assert.Contains("no such column", failure.Message, StringComparison.OrdinalIgnoreCase);

            // The column the derived table does expose still resolves through the qualifier.
            var row = Assert.Single(database.ExecuteQuery("SELECT v.id FROM (SELECT c.id, c.name FROM companies c) v"));
            Assert.Equal(1L, Convert.ToInt64(row["id"]));
        }
        finally
        {
            (database as IDisposable)?.Dispose();
        }
    }
}
