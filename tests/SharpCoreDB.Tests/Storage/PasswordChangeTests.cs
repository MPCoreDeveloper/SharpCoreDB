// <copyright file="PasswordChangeTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Storage;

using System;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// <see cref="DatabaseFactory.ChangePassword"/> re-keys an existing database given its current password.
/// <para>
/// The two layouts cost very different amounts of work, and both are covered here: a <c>.scdb</c> file re-wraps its
/// data-encryption-key under the new password (O(1), no data rewritten — the header was built for this), while a directory
/// database has no data-key indirection, so it is rewritten through the engine (schema as DDL, rows as SQL) into a sibling
/// directory that is then swapped in.
/// </para>
/// <para>
/// Every case checks the same three things a user cares about: the new password opens the database, the old one no longer
/// does, and nothing was lost — rows, CHECK constraints, indexes, views and the user store.
/// </para>
/// </summary>
public sealed class PasswordChangeTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_Password_{Guid.NewGuid():N}");

    public PasswordChangeTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public static TheoryData<string> Modes => new() { "directory", "single-file" };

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
    public void ChangePassword_ThenReopen_KeepsEveryRowAndConstraint(string mode)
    {
        var path = NewPath(mode);
        CreatePopulatedDatabase(path, "old-password");

        var change = _factory.ChangePassword(path, "old-password", "new-password");
        Assert.True(change.Success, change.ErrorMessage);

        // The old password is gone...
        Assert.ThrowsAny<Exception>(() => _factory.Create(path, "old-password"));

        // ...the new one opens it, with the schema, the rows and the catalogue intact.
        var reopened = _factory.Create(path, "new-password");
        try
        {
            Assert.Equal("first", Convert.ToString(Assert.Single(reopened.ExecuteQuery("SELECT body FROM notes"))["body"]));
            Assert.Equal(2, ((IMetadataProvider)reopened).GetConstraints("notes").Count(c => c.Kind == ConstraintKind.Check));
            Assert.Contains(((IMetadataProvider)reopened).GetViews(), view => view.Name == "all_notes");
            Assert.Contains(
                reopened.ExecuteQuery("SELECT index_name FROM information_schema.indexes WHERE table_name = 'notes' AND index_name = 'idx_notes_body'"),
                row => Convert.ToString(row["index_name"]) == "idx_notes_body");

            // Enforcement survived too: the CHECK still rejects a violating row.
            Assert.ThrowsAny<Exception>(() => reopened.ExecuteSQL("INSERT INTO notes (id, body, lo, hi) VALUES (3, '', 1, 2)"));
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void ChangePassword_CarriesTheUserStore(string mode)
    {
        var path = NewPath(mode);
        CreatePopulatedDatabase(path, "old-password");

        var seeded = _factory.Create(path, "old-password");
        try
        {
            seeded.CreateUser("alice", "secret");
        }
        finally
        {
            (seeded as IDisposable)?.Dispose();
        }

        var change = _factory.ChangePassword(path, "old-password", "new-password");
        Assert.True(change.Success, change.ErrorMessage);

        var reopened = _factory.Create(path, "new-password");
        try
        {
            // users.json (directory) and the sys:users block (.scdb) are encrypted with the master key, so a faithful
            // rewrite has to carry the users across in either layout.
            Assert.True(reopened.Login("alice", "secret"));
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void ChangePassword_WithTheWrongCurrentPassword_FailsAndLeavesTheDatabaseUntouched(string mode)
    {
        var path = NewPath(mode);
        CreatePopulatedDatabase(path, "old-password");

        var change = _factory.ChangePassword(path, "not-the-password", "new-password");

        Assert.False(change.Success);
        Assert.False(string.IsNullOrWhiteSpace(change.ErrorMessage));

        // The original password still opens it, and the data is still there.
        var reopened = _factory.Create(path, "old-password");
        try
        {
            Assert.Equal("first", Convert.ToString(Assert.Single(reopened.ExecuteQuery("SELECT body FROM notes"))["body"]));
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void ChangePassword_ToTheSamePassword_IsRefused()
    {
        var path = NewPath("single-file");
        CreatePopulatedDatabase(path, "old-password");

        var change = _factory.ChangePassword(path, "old-password", "old-password");

        Assert.False(change.Success);
        Assert.Contains("same", change.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    private string NewPath(string mode) =>
        mode == "single-file" ? Path.Combine(_root, $"{Guid.NewGuid():N}.scdb") : Path.Combine(_root, Guid.NewGuid().ToString("N"));

    private void CreatePopulatedDatabase(string path, string password)
    {
        var database = path.EndsWith(".scdb", StringComparison.OrdinalIgnoreCase)
            ? CreateEncryptedSingleFile(path, password)
            : _factory.Create(path, password);

        try
        {
            database.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT CHECK (length(body) > 0), lo INTEGER, hi INTEGER, CHECK (lo <= hi))");
            database.ExecuteSQL("INSERT INTO notes (id, body, lo, hi) VALUES (1, 'first', 1, 2)");
            database.ExecuteSQL("CREATE VIEW all_notes AS SELECT id, body FROM notes");
            database.ExecuteSQL("CREATE INDEX idx_notes_body ON notes(body)");
            database.Flush();
        }
        finally
        {
            (database as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// A <c>.scdb</c> file only has a password to change when it was created with encryption: the factory's plain
    /// <c>Create</c> path uses <c>CreateSingleFileDefault()</c>, which is unencrypted.
    /// </summary>
    private IDatabase CreateEncryptedSingleFile(string path, string password)
    {
        var options = DatabaseOptions.CreateSingleFileDefault(enableEncryption: true);
        options.EncryptionPassword = password;
        return _factory.CreateWithOptions(path, password, options);
    }
}
