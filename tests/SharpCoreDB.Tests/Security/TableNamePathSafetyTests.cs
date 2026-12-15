// <copyright file="TableNamePathSafetyTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Security;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using System;
using System.IO;
using System.Threading.Tasks;
using Xunit;

/// <summary>
/// Pins that a table name cannot steer the filesystem (SonarCloud
/// <c>roslyn.sonaranalyzer.security.cs:S2083</c>, BLOCKER). A directory-mode table lives in one file,
/// <c>&lt;database directory&gt;/&lt;name&gt;.dat</c>, and both the <c>CREATE TABLE</c> name and the
/// <c>ALTER TABLE … RENAME TO</c> target come from the statement itself — before <see cref="TableNameRules"/> a name
/// carrying <c>..</c> created, moved or deleted a file <em>outside</em> the database directory.
/// </summary>
public sealed class TableNamePathSafetyTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root;

    public TableNamePathSafetyTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _root = Path.Combine(Path.GetTempPath(), $"SCDB_TableNameSafety_{Guid.NewGuid():N}");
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
        catch
        {
            // the test's own temp directory: a locked handle must not fail the run
        }
    }

    /// <summary>
    /// Files beside a database directory that are <em>not</em> its lock file: issue #675 gives every directory-layout
    /// database a <c>&lt;name&gt;.lock</c> sibling by design, so a test that proves "nothing escaped" must not count it.
    /// </summary>
    /// <param name="root">The directory the databases live in.</param>
    /// <returns>The files that have no business being there.</returns>
    private static string[] StrayFilesBeside(string root)
    {
        var files = Directory.GetFiles(root);
        var stray = new System.Collections.Generic.List<string>(files.Length);
        foreach (var file in files)
        {
            if (!file.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
            {
                stray.Add(file);
            }
        }

        return [.. stray];
    }
    private IDatabase Create(string name)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        return _factory.Create(dir, "pw", isReadOnly: false, config: new DatabaseConfig { NoEncryptMode = true });
    }

    [Theory]
    [InlineData("../escaped")]
    [InlineData("..\\escaped")]
    [InlineData("sub/escaped")]
    [InlineData("C:\\Windows\\escaped")]
    public async Task CreateTable_NameThatEscapesTheDatabaseDirectory_IsRejectedAndWritesNothing(string tableName)
    {
        var name = "create_" + Guid.NewGuid().ToString("N");
        await using var db = Create(name);

        Assert.Throws<ArgumentException>(() => db.ExecuteSQL($"CREATE TABLE \"{tableName}\" (id INTEGER)"));

        Assert.False(db.TryGetTable(tableName, out _));

        // Nothing was written where the traversal pointed: no table file beside the database directory, none in it.
        var strayFiles = StrayFilesBeside(_root);
        Assert.True(strayFiles.Length == 0, "stray files beside the database directory: " + string.Join(", ", strayFiles));
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, name), "*.dat"));
    }

    [Theory]
    [InlineData("../pwned")]
    [InlineData("..\\pwned")]
    public async Task AlterTableRename_TargetThatEscapesTheDatabaseDirectory_IsRejectedAndLeavesTheTableIntact(
        string target)
    {
        var name = "alter_" + Guid.NewGuid().ToString("N");
        await using var db = Create(name);
        db.ExecuteSQL("CREATE TABLE notes (id INTEGER)");
        db.ExecuteSQL("INSERT INTO notes (id) VALUES (1)");

        Assert.Throws<ArgumentException>(() => db.ExecuteSQL($"ALTER TABLE notes RENAME TO \"{target}\""));

        // The catalog and the data file are untouched — the rejection happens before the metadata is rewritten.
        Assert.True(db.TryGetTable("notes", out _));
        Assert.Single(db.ExecuteQuery("SELECT id FROM notes"));
        Assert.True(File.Exists(Path.Combine(_root, name, "notes.dat")));
        Assert.Empty(StrayFilesBeside(_root));
    }

    [Fact]
    public async Task AlterTableRename_QuotedTarget_RegistersTheBareName()
    {
        await using var db = Create("quoted_rename");
        db.ExecuteSQL("CREATE TABLE notes (id INTEGER)");

        // A quoted target is an identifier like any other: the catalog is keyed by the bare name.
        db.ExecuteSQL("ALTER TABLE notes RENAME TO [renamed]");

        Assert.True(db.TryGetTable("renamed", out _), "a rename to [renamed] must register the table as renamed");
        Assert.False(db.TryGetTable("[renamed]", out _));
    }

    [Fact]
    public async Task CreateTable_QuotedNameWithDots_IsStillSupported()
    {
        // The guard rejects paths, not SQLite's identifiers: dots inside a name stay legal and stay one file.
        await using var db = Create("allowed");
        db.ExecuteSQL("CREATE TABLE [my.table] (id INTEGER)");

        Assert.True(db.TryGetTable("my.table", out _));
        db.ExecuteSQL("INSERT INTO [my.table] (id) VALUES (1)");
        Assert.Single(db.ExecuteQuery("SELECT id FROM [my.table]"));
        Assert.True(File.Exists(Path.Combine(_root, "allowed", "my.table.dat")));
    }

    [Theory]
    [InlineData("notes", true)]
    [InlineData("my.table", true)]
    [InlineData("order-lines_v2", true)]
    [InlineData("..", false)]
    [InlineData(".", false)]
    [InlineData("..\\notes", false)]
    [InlineData("../notes", false)]
    [InlineData("a/b", false)]
    [InlineData("notes.dat ", false)]
    [InlineData("notes.", false)]
    [InlineData("bad:name", false)]
    public void IsSafe_ClassifiesTheNameAsOnePathSegment(string tableName, bool expected) =>
        Assert.Equal(expected, TableNameRules.IsSafe(tableName));
}
