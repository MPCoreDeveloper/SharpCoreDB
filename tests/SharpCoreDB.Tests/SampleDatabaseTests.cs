// <copyright file="SampleDatabaseTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Issue #676 item 8: a sample database built by one documented call, so every tool can be tested against the same thing.
/// The counts and answers here are the documentation's promise.
/// </summary>
public sealed class SampleDatabaseTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_Sample_{Guid.NewGuid():N}");

    public SampleDatabaseTests()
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
            // A leftover temp directory is not a test result.
        }
    }

    private IDatabase Create(string name)
    {
        var path = name.EndsWith(".scdb", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(_root, name)
            : Path.Combine(_root, name);

        return _factory.Create(path, "sample-password");
    }

    [Theory]
    [InlineData("sample.scdb")]
    [InlineData("sample-directory")]
    public void Seed_BothStorageLayouts_BuildsTheSameSample(string name)
    {
        var db = Create(name);
        try
        {
            var created = SampleDatabase.Seed(db);

            Assert.Equal(6, created.Count);
            Assert.Equal(2L, Convert.ToInt64(db.ExecuteQuery("SELECT COUNT(*) FROM authors")[0]["COUNT(*)"]));
            Assert.Equal(3L, Convert.ToInt64(db.ExecuteQuery("SELECT COUNT(*) FROM books")[0]["COUNT(*)"]));

            var leGuin = db.ExecuteQuery("SELECT title FROM books WHERE author_id = 1 ORDER BY title");
            Assert.Equal(["The Dispossessed", "The Left Hand of Darkness"],
                leGuin.Select(row => Convert.ToString(row["title"])).ToArray());

            var view = db.ExecuteQuery("SELECT title FROM recent_loans");
            Assert.Equal(3, view.Count);

            var metadata = db.GetColumns("books");
            Assert.Contains(metadata, column => string.Equals(column.Name, "embedding", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            db.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    [Fact]
    public void CreateView_WithIfNotExists_RegistersUnderItsOwnNameAndRepeatsAsANoOp()
    {
        // Found while building the sample (issue #676 item 8): `CREATE VIEW IF NOT EXISTS recent_loans AS …` registered
        // the view under the name `IF`, so `SELECT … FROM recent_loans` answered "Table recent_loans does not exist".
        var db = Create("views.scdb");
        try
        {
            db.ExecuteSQL("CREATE TABLE books (id INTEGER PRIMARY KEY, title TEXT)");
            db.ExecuteSQL("INSERT INTO books VALUES (1, 'The Dispossessed')");

            db.ExecuteSQL("CREATE VIEW IF NOT EXISTS recent_loans AS SELECT title FROM books");
            db.ExecuteSQL("CREATE VIEW IF NOT EXISTS recent_loans AS SELECT title FROM books");

            var rows = db.ExecuteQuery("SELECT title FROM recent_loans");

            Assert.Single(rows);
            Assert.Equal("The Dispossessed", Convert.ToString(rows[0]["title"]));
        }
        finally
        {
            db.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    [Fact]
    public void Seed_Twice_DoesNotDuplicateTheRows()
    {
        var db = Create("idempotent.scdb");
        try
        {
            SampleDatabase.Seed(db);
            SampleDatabase.Seed(db);

            Assert.Equal(2L, Convert.ToInt64(db.ExecuteQuery("SELECT COUNT(*) FROM authors")[0]["COUNT(*)"]));
            Assert.Equal(3L, Convert.ToInt64(db.ExecuteQuery("SELECT COUNT(*) FROM books")[0]["COUNT(*)"]));
        }
        finally
        {
            db.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
