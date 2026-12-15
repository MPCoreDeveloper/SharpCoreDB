// <copyright file="InstancePoolKeyTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using SharpCoreDB.Data.Provider;
using Xunit;

/// <summary>
/// GHSA-64x6-xm68-562m: the provider's instance pool was keyed by a 32-bit hash of the lower-cased connection string
/// and password, and a hit was trusted, so a password that differed only in case was let in and two databases could
/// share one instance. The pool is now keyed by the full path plus the exact password.
/// </summary>
public sealed class InstancePoolKeyTests : IDisposable
{
    private readonly string _root;

    public InstancePoolKeyTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"SCDB_PoolKey_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    private string NewDatabasePath(string name) => Path.Combine(_root, name);

    [Fact]
    public void Open_SamePathWithThePasswordInAnotherCase_IsRefused()
    {
        var path = NewDatabasePath("case");

        using (var first = new SharpCoreDBConnection($"Path={path};Password=PassWord123!"))
        {
            first.Open();
            using var command = first.CreateCommand();
            command.CommandText = "CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT)";
            command.ExecuteNonQuery();

            // The password differs only in case. It used to be let in and answered from the open instance.
            using var second = new SharpCoreDBConnection($"Path={path};Password=password123!");

            Assert.ThrowsAny<Exception>(() => second.Open());
            Assert.NotEqual(System.Data.ConnectionState.Open, second.State);

            // The first connection and its data are untouched.
            using var read = first.CreateCommand();
            read.CommandText = "SELECT COUNT(*) FROM notes";
            Assert.Equal(0L, Convert.ToInt64(read.ExecuteScalar()));
        }
    }

    [Fact]
    public void Open_SamePathWithTheSamePassword_SharesOneInstance()
    {
        var path = NewDatabasePath("shared");

        using var first = new SharpCoreDBConnection($"Path={path};Password=shared-password");
        first.Open();

        using var second = new SharpCoreDBConnection($"Path={path};Password=shared-password");
        second.Open();

        Assert.Same(first.DbInstance, second.DbInstance);

        // Both release cleanly; the second must not dispose the instance the first is still using.
        second.Close();
        using var command = first.CreateCommand();
        command.CommandText = "CREATE TABLE still_here (id INTEGER)";
        command.ExecuteNonQuery();
    }

    [Fact]
    public void Open_TwoDifferentDatabases_GetTheirOwnInstance()
    {
        var pathA = NewDatabasePath("one");
        var pathB = NewDatabasePath("two");

        using var a = new SharpCoreDBConnection($"Path={pathA};Password=PassWord123!");
        a.Open();

        using var b = new SharpCoreDBConnection($"Path={pathB};Password=PassWord123!");
        b.Open();

        Assert.NotSame(a.DbInstance, b.DbInstance);
    }
}
