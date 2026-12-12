// <copyright file="DirectoryDisposeReleaseTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Storage;

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Issue #663: a directory database opened through <c>DatabaseFactory.CreateWithOptions</c> and closed with
/// <see cref="IAsyncDisposable.DisposeAsync"/> used to keep the table payload files open
/// (<c>&lt;table&gt;.dat</c> and the fixed-width overflow arena <c>&lt;table&gt;.ovf</c>), so the directory could not be
/// renamed and <c>DatabaseFactory.ChangePassword</c> — whose directory path ends in <c>Directory.Move</c> — failed with
/// "Access to the path '&lt;db dir&gt;' is denied" in the very process that had opened the database.
/// <para>
/// The cases below pin the contract the reporter asked for: once <see cref="IAsyncDisposable.DisposeAsync"/> completes,
/// every file in the database directory can be opened exclusively, and a password rotation in that same process succeeds.
/// </para>
/// </summary>
public sealed class DirectoryDisposeReleaseTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_DisposeRelease_{Guid.NewGuid():N}");

    public DirectoryDisposeReleaseTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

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

    [Fact]
    public async Task DisposeAsync_DirectoryDatabase_ReleasesEveryTableFileHandle()
    {
        var dbPath = Path.Combine(_root, "welcome-db");
        await OpenInsertAndDisposeAsync(dbPath, "pw");

        // The overflow arena is part of the report: without a .ovf file this test would not cover the second handle.
        Assert.True(File.Exists(Path.Combine(dbPath, "welcome.ovf")), "welcome.ovf was not created — the arena handle is not covered");

        var stillOpen = new List<string>();
        foreach (var file in Directory.GetFiles(dbPath))
        {
            try
            {
                using var probe = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException exception)
            {
                stillOpen.Add($"{Path.GetFileName(file)}: {exception.Message}");
            }
        }

        Assert.True(
            stillOpen.Count == 0,
            "DisposeAsync left file handles open: " + string.Join(" | ", stillOpen));
    }

    [Fact]
    public async Task DisposeAsync_DirectoryDatabase_LeavesTheFolderRenameable()
    {
        // The reporter's own step, and the operation ChangePassword's directory swap needs: a rename of the folder.
        // The probe case above checks every file; this one checks the folder-level operation end to end.
        var dbPath = Path.Combine(_root, "renamable-db");
        await OpenInsertAndDisposeAsync(dbPath, "pw");

        var renamed = dbPath + ".renamed";
        Directory.Move(dbPath, renamed);
        Directory.Move(renamed, dbPath);

        // ...and the database is still the database it was, not just an unlocked folder.
        var reopened = _factory.Create(dbPath, "pw");
        try
        {
            Assert.Single(reopened.ExecuteQuery("SELECT id FROM welcome WHERE id = 1"));
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public async Task ChangePassword_DirectoryDatabaseOpenedEarlierInTheSameProcess_Succeeds()
    {
        var dbPath = Path.Combine(_root, "rotate-db");
        await OpenInsertAndDisposeAsync(dbPath, "pw");

        var change = _factory.ChangePassword(dbPath, "pw", "pw2", config: null, DatabaseOptions.CreateDirectoryDefault());

        Assert.True(change.Success, change.ErrorMessage + Environment.NewLine + DescribeLockedFiles(dbPath));

        // And the rotation is real: the new password opens the database and the row is still there.
        var reopened = _factory.Create(dbPath, "pw2");
        try
        {
            var rows = reopened.ExecuteQuery("SELECT id, body FROM welcome");
            var row = Assert.Single(rows, r => Convert.ToInt64(r["id"]) == 1L);
            Assert.Equal("hello from the disposed session", Convert.ToString(row["body"]));

            // The arena value too — the .ovf handle is the one the reporter saw locked as well.
            var overflowed = Assert.Single(reopened.ExecuteQuery("SELECT body FROM welcome WHERE id = 2"));
            Assert.Equal(UpdatedLongBodyAgain, Convert.ToString(overflowed["body"]));
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void Dispose_DirectoryDatabase_ReleasesEveryTableFileHandle()
    {
        var dbPath = Path.Combine(_root, "sync-db");
        CreateAndPopulate(dbPath, "pw", out var database);
        (database as IDisposable)?.Dispose();

        var stillOpen = new List<string>();
        foreach (var file in Directory.GetFiles(dbPath))
        {
            try
            {
                using var probe = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException exception)
            {
                stillOpen.Add($"{Path.GetFileName(file)}: {exception.Message}");
            }
        }

        Assert.True(
            stillOpen.Count == 0,
            "Dispose left file handles open: " + string.Join(" | ", stillOpen));
    }

    [Fact]
    public async Task DisposeAsync_SingleFileDatabase_ReleasesTheFileHandle()
    {
        // The other layout from the issue's "Regression test" note: a .scdb file must also be renameable once
        // DisposeAsync returns, even though its password rotation never swaps a directory.
        var path = Path.Combine(_root, "single.scdb");
        var database = _factory.CreateWithOptions(path, "pw", DatabaseOptions.CreateSingleFileDefault());
        try
        {
            database.ExecuteSQL("CREATE TABLE welcome (id INTEGER PRIMARY KEY, body TEXT)");
            database.ExecuteSQL("INSERT INTO welcome (id, body) VALUES (1, 'hello')");
            database.Flush();
        }
        finally
        {
            await ((IAsyncDisposable)database).DisposeAsync();
        }

        var renamed = path + ".moved";
        using (var probe = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.True(probe.Length > 0);
        }

        File.Move(path, renamed);
        Assert.True(File.Exists(renamed));
    }

    [Fact]
    public async Task ChangePassword_DirectoryDatabaseWithAUserStoreOpenedEarlier_Succeeds()
    {
        // SCDMS's shape: the studio's directories carry a user store, so users.json is the third file whose handle
        // must be gone before the swap (the reporter's listing shows it beside meta.dat and .salt).
        var dbPath = Path.Combine(_root, "users-db");
        var options = DatabaseOptions.CreateDirectoryDefault();
        var database = _factory.CreateWithOptions(dbPath, "pw", options);
        try
        {
            database.ExecuteSQL("CREATE TABLE welcome (id INTEGER PRIMARY KEY, body TEXT)");
            database.ExecuteSQL("INSERT INTO welcome (id, body) VALUES (1, 'hello')");
            database.CreateUser("alice", "secret");
            database.Flush();
        }
        finally
        {
            await ((IAsyncDisposable)database).DisposeAsync();
        }

        var change = _factory.ChangePassword(dbPath, "pw", "pw2", config: null, DatabaseOptions.CreateDirectoryDefault());
        Assert.True(change.Success, change.ErrorMessage + Environment.NewLine + DescribeLockedFiles(dbPath));

        var reopened = _factory.Create(dbPath, "pw2");
        try
        {
            Assert.True(reopened.Login("alice", "secret"));
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    private async Task OpenInsertAndDisposeAsync(string dbPath, string password)
    {
        CreateAndPopulate(dbPath, password, out var database);
        await ((IAsyncDisposable)database).DisposeAsync();
    }

    /// <summary>
    /// Creates the reporter's shape: a table with a variable-length column and a value long enough to live in the
    /// fixed-width overflow arena, so both <c>welcome.dat</c> and <c>welcome.ovf</c> exist and have to be released.
    /// <para>
    /// The two same-length UPDATEs at the end are deliberate: the first frees an arena block of that length and appends,
    /// the second claims the freed block and overwrites it in place through the cached <c>.ovf</c> write handle — which
    /// is how the reporter's second locked file, <c>welcome.ovf</c>, came to be open after the dispose.
    /// </para>
    /// </summary>
    private void CreateAndPopulate(string dbPath, string password, out IDatabase database)
    {
        var options = DatabaseOptions.CreateDirectoryDefault();
        database = _factory.CreateWithOptions(dbPath, password, options);
        database.ExecuteSQL("CREATE TABLE welcome (id INTEGER PRIMARY KEY, body TEXT)");
        database.ExecuteSQL("INSERT INTO welcome (id, body) VALUES (1, 'hello from the disposed session')");
        database.ExecuteSQL($"INSERT INTO welcome (id, body) VALUES (2, '{LongBody}')");
        database.ExecuteSQL($"UPDATE welcome SET body = '{UpdatedLongBody}' WHERE id = 2");
        database.ExecuteSQL($"UPDATE welcome SET body = '{UpdatedLongBodyAgain}' WHERE id = 2");
        database.Flush();
    }

    /// <summary>
    /// Names every file in the database directory that still refuses an exclusive open. Used in the assertion message
    /// so a failing run says <em>which</em> handle survived instead of only that a rename was denied.
    /// </summary>
    private static string DescribeLockedFiles(string dbPath)
    {
        var locked = new List<string>();
        foreach (var file in Directory.GetFiles(dbPath))
        {
            try
            {
                using var probe = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                locked.Add(Path.GetFileName(file));
            }
        }

        return locked.Count == 0 ? "No file in the directory is locked." : "Still locked: " + string.Join(", ", locked);
    }

    private const string LongBody =
        "the overflow arena holds this value because it does not fit into the fixed-width record inline slot";

    private static readonly string UpdatedLongBody = "The" + LongBody[3..];

    private static readonly string UpdatedLongBodyAgain = "THe" + LongBody[3..];
}
