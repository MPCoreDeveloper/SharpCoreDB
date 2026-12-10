// <copyright file="AutoIncrementTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Storage;

using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Storage.Scdb;
using Xunit;

/// <summary>
/// An auto-increment key continues where the data left off — after a reopen, and after a logical copy.
/// <para>
/// A key generator that restarts at 1 hands out an id that is already taken: the insert fails on the primary key, or worse
/// reuses the id of a deleted row. SQLite's <c>AUTOINCREMENT</c> guarantees neither happens, and the directory layout
/// already persists its counters; the single-file layout kept its counter in a field that started at 1 on every open.
/// </para>
/// </summary>
public sealed class AutoIncrementTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_AutoInc_{Guid.NewGuid():N}");

    public AutoIncrementTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public static TheoryData<string> Modes => new() { "directory", "single-file" };

    /// <summary>
    /// A path for the mode — the <c>.scdb</c> extension is what selects single-file storage, so a mode without it silently
    /// tests the directory layout.
    /// </summary>
    /// <param name="name">The database name.</param>
    private string NewPath(string name) =>
        name.StartsWith("single-file", StringComparison.Ordinal)
            ? Path.Combine(_root, name + ".scdb")
            : Path.Combine(_root, name);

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
    [MemberData(nameof(Modes))]
    public void AutoIncrement_AfterAReopen_ContinuesWhereTheDataLeftOff(string mode)
    {
        var path = NewPath(mode);

        var database = _factory.Create(path, "pw");
        try
        {
            database.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT)");
            database.ExecuteSQL("INSERT INTO notes (name) VALUES ('a')");
            database.ExecuteSQL("INSERT INTO notes (name) VALUES ('b')");
        }
        finally
        {
            (database as IDisposable)?.Dispose();
        }

        var reopened = _factory.Create(path, "pw");
        try
        {
            // The generator has to look at the rows (1 and 2 exist), not restart at 1.
            reopened.ExecuteSQL("INSERT INTO notes (name) VALUES ('c')");

            Assert.Equal(
                "1,2,3",
                string.Join(",", reopened.ExecuteQuery("SELECT id FROM notes ORDER BY id").ConvertAll(row => Convert.ToString(row["id"]))));
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void AutoIncrement_AfterADelete_DoesNotReuseTheDeletedKey(string mode)
    {
        var path = NewPath(mode + "-reuse");

        var database = _factory.Create(path, "pw");
        try
        {
            database.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT)");
            database.ExecuteSQL("INSERT INTO notes (name) VALUES ('a')");
            database.ExecuteSQL("INSERT INTO notes (name) VALUES ('b')");
            database.ExecuteSQL("INSERT INTO notes (name) VALUES ('c')");
            database.ExecuteSQL("DELETE FROM notes WHERE id = 3");
        }
        finally
        {
            (database as IDisposable)?.Dispose();
        }

        var reopened = _factory.Create(path, "pw");
        try
        {
            reopened.ExecuteSQL("INSERT INTO notes (name) VALUES ('d')");

            // AUTOINCREMENT never reuses: the deleted 3 stays retired, so this is 4 — not the max(id)+1 of the data (3).
            Assert.Equal(
                "1,2,4",
                string.Join(",", reopened.ExecuteQuery("SELECT id FROM notes ORDER BY id").ConvertAll(row => Convert.ToString(row["id"]))));
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData("directory-to-single-file")]
    [InlineData("single-file-to-directory")]
    public async Task AutoIncrement_SurvivesALogicalCopy_EvenWhenTheHighestKeysWereDeleted(string direction)
    {
        var sourcePath = Path.Combine(_root, direction + "-src");
        var targetPath = Path.Combine(_root, direction + "-dst");
        if (direction == "single-file-to-directory")
        {
            sourcePath += ".scdb";
        }
        else
        {
            targetPath += ".scdb";
        }

        var source = _factory.Create(sourcePath, "pw");
        try
        {
            source.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT)");
            for (int i = 1; i <= 5; i++)
            {
                source.ExecuteSQL($"INSERT INTO notes (name) VALUES ('row{i}')");
            }

            // The retired ids are ABOVE the surviving maximum — the only case where a copy that just replays rows gets the
            // counter wrong: it would hand out 3 again, a key the source had already burned.
            source.ExecuteSQL("DELETE FROM notes WHERE id >= 3");
        }
        finally
        {
            (source as IDisposable)?.Dispose();
        }

        using (var migrator = new ScdbMigrator(sourcePath, targetPath, "pw", "pw"))
        {
            var result = await migrator.MigrateAsync();
            Assert.True(result.Success, result.ErrorMessage);
        }

        var target = _factory.Create(targetPath, "pw");
        try
        {
            target.ExecuteSQL("INSERT INTO notes (name) VALUES ('after-copy')");

            Assert.Equal(
                "1,2,6",
                string.Join(",", target.ExecuteQuery("SELECT id FROM notes ORDER BY id").ConvertAll(row => Convert.ToString(row["id"]))));
        }
        finally
        {
            (target as IDisposable)?.Dispose();
        }
    }
}
