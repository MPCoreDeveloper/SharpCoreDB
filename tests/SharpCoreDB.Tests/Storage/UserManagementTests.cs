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
}
