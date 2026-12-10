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
}
