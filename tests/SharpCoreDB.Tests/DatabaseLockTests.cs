// <copyright file="DatabaseLockTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Storage;
using Xunit;

/// <summary>
/// Issue #675: one process at a time on one database. Two processes writing one file keep separate caches, free-space
/// maps and WAL state, so the second one writes over the first one's blocks and committed rows disappear silently.
/// </summary>
public sealed class DatabaseLockTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root;

    public DatabaseLockTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _root = Path.Combine(Path.GetTempPath(), $"SCDB_Lock_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    /// <summary>What another process holding the database looks like to this one: the lock file, held exclusively.</summary>
    private static FileStream HoldLikeAnotherProcess(string lockPath)
    {
        var bytes = Encoding.UTF8.GetBytes("pid 999999 another-process\n");
        var stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush();
        return stream;
    }

    [Fact]
    public void SingleFile_InAFolderThatDoesNotExist_SaysSoRatherThanThatAnotherProcessHoldsIt()
    {
        var path = Path.Combine(_root, "no-such-folder", "app.scdb");

        var error = Assert.Throws<DirectoryNotFoundException>(() => _factory.Create(path, "lock-password"));

        Assert.Contains("does not exist", error.Message, StringComparison.Ordinal);
        Assert.Contains(Path.Combine(_root, "no-such-folder"), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SingleFile_HeldByAnotherProcess_IsRefusedWithTheRemedyInTheMessage()
    {
        var path = Path.Combine(_root, "held.scdb");
        var writer = _factory.Create(path, "lock-password");
        writer.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT)");
        writer.ForceSave();
        writer.DisposeAsync().AsTask().GetAwaiter().GetResult();

        var lockPath = DatabaseFileLock.ForFile(path);
        using var other = HoldLikeAnotherProcess(lockPath);

        var ex = Assert.Throws<DatabaseInUseException>(() => _factory.Create(path, "lock-password"));

        Assert.Contains("already open by another process", ex.Message, StringComparison.Ordinal);
        Assert.Contains("close it there", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SingleFile_HeldByAnotherProcess_ReadOnlyOpenIsRefusedToo()
    {
        // A reader beside a writer in another process is not a supported combination either: the writer moves blocks and
        // rewrites the table directory while the reader walks it.
        var path = Path.Combine(_root, "held-ro.scdb");
        var writer = _factory.Create(path, "lock-password");
        writer.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT)");
        writer.ForceSave();
        writer.DisposeAsync().AsTask().GetAwaiter().GetResult();

        using var other = HoldLikeAnotherProcess(DatabaseFileLock.ForFile(path));

        var ex = Assert.Throws<DatabaseInUseException>(() => _factory.Create(path, "lock-password", isReadOnly: true));
        Assert.Contains("already open by another process", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SingleFile_LockIsReleasedOnDispose_SoTheNextOpenSeesTheCommittedRow()
    {
        var path = Path.Combine(_root, "released.scdb");

        var first = _factory.Create(path, "lock-password");
        first.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT)");
        first.ExecuteSQL("INSERT INTO notes (id, body) VALUES (1, 'committed')");
        first.ForceSave();
        first.DisposeAsync().AsTask().GetAwaiter().GetResult();

        // The same thing a second process does: no lock holder is left, so this open is allowed and reads the row.
        var second = _factory.Create(path, "lock-password");
        try
        {
            var rows = second.ExecuteQuery("SELECT body FROM notes", new Dictionary<string, object?>());
            Assert.Equal("committed", Convert.ToString(Assert.Single(rows)["body"]));
        }
        finally
        {
            second.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    [Fact]
    public void SingleFile_LockIsReferenceCountedPerPath()
    {
        // The provider hands several connections one instance; the storage layer must not refuse the second handle.
        var path = Path.Combine(_root, "shared.scdb");
        var lockPath = DatabaseFileLock.ForFile(path);

        using (var first = DatabaseFileLock.Acquire(lockPath, path, mayCreate: true))
        using (var second = DatabaseFileLock.Acquire(lockPath, path, mayCreate: true))
        {
            Assert.NotNull(first);
            Assert.NotNull(second);
        }

        // Both released: the next acquisition has to succeed rather than find a stale entry.
        using var third = DatabaseFileLock.Acquire(lockPath, path, mayCreate: true);
        Assert.NotNull(third);
    }

    [Fact]
    public void SingleFile_ReadOnlyOpenDoesNotCreateALockFile()
    {
        // The read-only promise covers the lock too: no lock file appears next to a database that has none.
        var path = Path.Combine(_root, "plain.scdb");
        var writer = _factory.Create(path, "lock-password");
        writer.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT)");
        writer.ForceSave();
        writer.DisposeAsync().AsTask().GetAwaiter().GetResult();

        var lockPath = DatabaseFileLock.ForFile(path);
        File.Delete(lockPath);

        var reader = _factory.Create(path, "lock-password", isReadOnly: true);
        try
        {
            Assert.Empty(reader.ExecuteQuery("SELECT body FROM notes", new Dictionary<string, object?>()));
        }
        finally
        {
            reader.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        Assert.False(File.Exists(lockPath), "a read-only open must not create the lock file");
    }

    [Fact]
    public void SingleFile_LockFileNamesTheOwningProcessInItsContent()
    {
        // The lock file is left behind when the holder exits, and it names the process that wrote it: that is what makes a
        // stale lock file harmless (blocks nobody) yet informative (says who was there last).
        var path = Path.Combine(_root, "diagnostics.scdb");
        var lockPath = DatabaseFileLock.ForFile(path);

        DatabaseFileLock.Acquire(lockPath, path, mayCreate: true).Dispose();

        var content = File.ReadAllText(lockPath);
        Assert.Contains($"pid {Environment.ProcessId} ", content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Directory_TakesALockBesideTheDirectory()
    {
        var path = Path.Combine(_root, "directory-db");
        var db = _factory.Create(path, "lock-password");
        await db.DisposeAsync();

        // Beside, not inside: a lock file inside the directory would make `Directory.Delete(path, true)` fail on a
        // database that is open, and a backup that copies the directory would copy the lock with it.
        Assert.True(File.Exists(path + ".lock"));
        Assert.True(Directory.Exists(path));
        Assert.False(File.Exists(Path.Combine(path, ".sharpcoredb.lock")));
    }

    [Fact]
    public async Task Directory_HeldByAnotherProcess_IsRefused()
    {
        var path = Path.Combine(_root, "directory-held");
        var db = _factory.Create(path, "lock-password");
        await db.DisposeAsync();

        using var holder = HoldLikeAnotherProcess(path + ".lock");

        var ex = Assert.ThrowsAny<InvalidOperationException>(() => _factory.Create(path, "lock-password"));
        Assert.Contains("already open by another process", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Directory_ReadOnlyOpen_DoesNotCreateALockFile()
    {
        var path = Path.Combine(_root, "directory-readonly");
        var db = _factory.Create(path, "lock-password");
        db.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY)");
        await db.DisposeAsync();
        File.Delete(path + ".lock");

        var reader = _factory.Create(path, "lock-password", isReadOnly: true);
        await reader.DisposeAsync();

        Assert.False(File.Exists(path + ".lock"), "a read-only open must not create a lock file");
    }

    [Fact]
    public async Task Directory_WriterAfterALockFreeReadOnlyOpen_ReallyHoldsTheLock()
    {
        // Found while adding this lock: a read-only open that found no lock file registered a holder owning no handle, so
        // the read-write open after it joined that holder and held no operating-system lock at all.
        var path = Path.Combine(_root, "directory-late-writer");
        var db = _factory.Create(path, "lock-password");
        await db.DisposeAsync();
        File.Delete(path + ".lock");

        var reader = _factory.Create(path, "lock-password", isReadOnly: true);
        await reader.DisposeAsync();

        var writer = _factory.Create(path, "lock-password");
        try
        {
            using var rival = new FileStream(path + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.Fail("the writer holds no lock: another handle could take the lock file");
        }
        catch (IOException)
        {
            // Expected: the writer holds the file with FileShare.None.
        }
        finally
        {
            await writer.DisposeAsync();
        }
    }
}
