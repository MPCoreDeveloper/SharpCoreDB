// <copyright file="UserManagementTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Storage;

using System;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// The user store can be managed, not only populated: list, test, delete and change a user's password — on both layouts,
/// and with the changes surviving a reopen.
/// </summary>
public sealed class UserManagementTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_UserAdmin_{Guid.NewGuid():N}");

    public UserManagementTests()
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
    public void UserLifecycle_ListChangeAndDelete_WorkAndSurviveAReopen(string mode)
    {
        var path = Path.Combine(_root, mode);

        var database = _factory.Create(path, "pw");
        try
        {
            database.CreateUser("alice", "secret");
            database.CreateUser("bob", "hunter2");

            Assert.True(database.UserExists("alice"));
            Assert.False(database.UserExists("carol"));
            Assert.Equal(["alice", "bob"], database.GetUsers());

            // A password change needs the current one; it rotates the salt too, so the old password stops working.
            Assert.False(database.ChangeUserPassword("alice", "wrong", "better"));
            Assert.False(database.ChangeUserPassword("carol", "secret", "better"));
            Assert.True(database.ChangeUserPassword("alice", "secret", "better"));
            Assert.False(database.Login("alice", "secret"));
            Assert.True(database.Login("alice", "better"));

            Assert.True(database.DeleteUser("bob"));
            Assert.False(database.DeleteUser("bob"));
            Assert.False(database.Login("bob", "hunter2"));
            Assert.Equal(["alice"], database.GetUsers());
        }
        finally
        {
            (database as IDisposable)?.Dispose();
        }

        var reopened = _factory.Create(path, "pw");
        try
        {
            // The store persisted: the deleted user stays deleted, the rotated password stays rotated.
            Assert.Equal(["alice"], reopened.GetUsers());
            Assert.True(reopened.Login("alice", "better"));
            Assert.False(reopened.Login("alice", "secret"));
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void TwoHandles_DoNotLoseEachOthersUserChanges()
    {
        // Directory storage: the user document is a file on disk, so a handle can re-read it. That is where the guarantee
        // lives — deleting a user through one handle must not be undone by a later write from another (a resurrected
        // account is a security problem, not a stale read), and a rotated password must not revert.
        var path = Path.Combine(_root, "two-handles");

        var multiWriter = new DatabaseConfig { ConcurrencyMode = ConcurrencyMode.MultiWriter };
        var first = _factory.Create(path, "pw", config: multiWriter);
        var second = _factory.Create(path, "pw", config: multiWriter);
        try
        {
            first.CreateUser("alice", "secret");

            // The second handle was opened before alice existed; its write must add bob without dropping her.
            second.CreateUser("bob", "hunter2");
            Assert.Equal(["alice", "bob"], first.GetUsers());
            Assert.True(second.Login("alice", "secret"));

            Assert.True(first.DeleteUser("alice"));
            second.CreateUser("carol", "pw-three");
            Assert.Equal(["bob", "carol"], first.GetUsers());
            Assert.False(first.UserExists("alice"));

            Assert.True(first.ChangeUserPassword("bob", "hunter2", "better"));
            second.CreateUser("dave", "pw-four");
            Assert.True(first.Login("bob", "better"));
            Assert.False(first.Login("bob", "hunter2"));
        }
        finally
        {
            (second as IDisposable)?.Dispose();
            (first as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void SingleFileUserStore_IsManagedThroughOneHandle()
    {
        // Single-file storage keeps its block registry per provider instance, so a *live* second handle cannot see the first
        // one's write at all (true for tables too). The safe model is therefore one handle for user changes; another handle
        // — a studio, a fresh metadata route — sees them when it opens the file. Documented in the manual and in
        // docs/sharpcoredb-known-issues.md §12.
        var path = Path.Combine(_root, "one-handle.scdb");

        var writer = _factory.Create(path, "pw");
        try
        {
            writer.CreateUser("alice", "secret");
            writer.CreateUser("bob", "hunter2");
            Assert.True(writer.DeleteUser("alice"));
            Assert.True(writer.ChangeUserPassword("bob", "hunter2", "better"));
        }
        finally
        {
            (writer as IDisposable)?.Dispose();
        }

        var reader = _factory.Create(path, "pw");
        try
        {
            Assert.Equal(["bob"], reader.GetUsers());
            Assert.True(reader.Login("bob", "better"));
            Assert.False(reader.Login("alice", "secret"));
        }
        finally
        {
            (reader as IDisposable)?.Dispose();
        }
    }
}
