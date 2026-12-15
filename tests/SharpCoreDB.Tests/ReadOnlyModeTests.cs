// <copyright file="ReadOnlyModeTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Data.Provider;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// The read-only mode: open one database twice in a process, once to write and once to read, and be sure a read-only
/// instance touches nothing. Read-write stays the default.
/// </summary>
public sealed class ReadOnlyModeTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root;

    public ReadOnlyModeTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _root = Path.Combine(Path.GetTempPath(), $"SCDB_ReadOnly_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    private string Seed(string name, bool singleFile, out string password)
    {
        password = "read-only-password";
        var path = Path.Combine(_root, singleFile ? $"{name}.scdb" : name);
        var db = _factory.Create(path, password);
        db.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT)");
        db.ExecuteSQL("INSERT INTO notes (id, body) VALUES (1, 'written')");
        db.ForceSave();
        db.DisposeAsync().AsTask().GetAwaiter().GetResult();
        return path;
    }

    private static void Dispose(IDatabase db) => db.DisposeAsync().AsTask().GetAwaiter().GetResult();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadOnly_ReadsWhatReadWriteWrote(bool singleFile)
    {
        var path = Seed(singleFile ? "ro" : "ro-dir", singleFile, out var password);

        var reader = _factory.Create(path, password, isReadOnly: true);
        try
        {
            var rows = reader.ExecuteQuery("SELECT body FROM notes", new Dictionary<string, object?>());
            Assert.Equal("written", Convert.ToString(Assert.Single(rows)["body"]));
        }
        finally
        {
            Dispose(reader);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadOnly_AndReadWrite_LiveSideBySideInOneProcess(bool singleFile)
    {
        var path = Seed(singleFile ? "pair" : "pair-dir", singleFile, out var password);

        var writer = _factory.Create(path, password);
        try
        {
            var reader = _factory.Create(path, password, isReadOnly: true);
            try
            {
                Assert.NotSame(writer, reader);

                // A read-only instance answers from the state it opened: the engine caches per instance, so what the
                // writer inserts while the reader is open is not visible to that reader. That is a snapshot read, and it
                // is the documented trade - reopen the reader (or use a read-write instance) to see later writes.
                var atOpen = reader.ExecuteQuery("SELECT body FROM notes ORDER BY id", new Dictionary<string, object?>());
                Assert.Equal(new[] { "written" }, atOpen.Select(r => Convert.ToString(r["body"])).ToArray());

                writer.ExecuteSQL("INSERT INTO notes (id, body) VALUES (2, 'while reading')");
                writer.ForceSave();

                var stillAtOpen = reader.ExecuteQuery("SELECT body FROM notes ORDER BY id", new Dictionary<string, object?>());
                Assert.Equal(new[] { "written" }, stillAtOpen.Select(r => Convert.ToString(r["body"])).ToArray());

                // And the reader refuses to write, with a message that says why.
                var ex = Assert.ThrowsAny<Exception>(
                    () => reader.ExecuteSQL("INSERT INTO notes (id, body) VALUES (3, 'nope')"));
                Assert.Contains("read", ex.Message, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                Dispose(reader);
            }

            // A reader opened afterwards sees both rows.
            var fresh = _factory.Create(path, password, isReadOnly: true);
            try
            {
                var reopened = fresh.ExecuteQuery("SELECT body FROM notes ORDER BY id", new Dictionary<string, object?>());
                Assert.Equal(new[] { "written", "while reading" }, reopened.Select(r => Convert.ToString(r["body"])).ToArray());
            }
            finally
            {
                Dispose(fresh);
            }
        }
        finally
        {
            Dispose(writer);
        }
    }

    [Fact]
    public void ReadOnly_RefusesEveryWriteStatement()
    {
        var path = Seed("refuse", singleFile: false, out var password);
        var reader = _factory.Create(path, password, isReadOnly: true);

        try
        {
            foreach (var sql in new[]
            {
                "INSERT INTO notes (id, body) VALUES (9, 'x')",
                "UPDATE notes SET body = 'x' WHERE id = 1",
                "DELETE FROM notes WHERE id = 1",
                "CREATE TABLE other (id INTEGER)",
                "DROP TABLE notes",
            })
            {
                Assert.ThrowsAny<Exception>(() => reader.ExecuteSQL(sql));
            }

            // The row is untouched.
            var rows = reader.ExecuteQuery("SELECT body FROM notes", new Dictionary<string, object?>());
            Assert.Equal("written", Convert.ToString(Assert.Single(rows)["body"]));
        }
        finally
        {
            Dispose(reader);
        }
    }

    [Fact]
    public void ReadOnly_DoesNotModifyTheDatabase()
    {
        var path = Seed("untouched", singleFile: false, out var password);
        var before = Snapshot(path);

        var reader = _factory.Create(path, password, isReadOnly: true);
        try
        {
            reader.ExecuteQuery("SELECT body FROM notes", new Dictionary<string, object?>());
            reader.Flush();
            reader.ForceSave();
        }
        finally
        {
            Dispose(reader);
        }

        Assert.Equal(before, Snapshot(path));
    }

    [Fact]
    public void ReadOnly_SingleFile_RefusesToCreateAMissingDatabase()
    {
        var missing = Path.Combine(_root, "does-not-exist.scdb");

        Assert.Throws<FileNotFoundException>(() => _factory.Create(missing, "pw", isReadOnly: true));
        Assert.False(File.Exists(missing), "a read-only open must not create the file");
    }

    [Fact]
    public void Provider_ReadOnlyAndReadWriteConnections_GetSeparateInstances()
    {
        var path = Seed("provider", singleFile: false, out var password);

        using var writer = new SharpCoreDBConnection($"Path={path};Password={password}");
        writer.Open();
        using var reader = new SharpCoreDBConnection($"Path={path};Password={password};ReadOnly=true");
        reader.Open();

        Assert.NotSame(writer.DbInstance, reader.DbInstance);

        using var select = reader.CreateCommand();
        select.CommandText = "SELECT body FROM notes";
        Assert.Equal("written", Convert.ToString(select.ExecuteScalar()));

        using var insert = reader.CreateCommand();
        insert.CommandText = "INSERT INTO notes (id, body) VALUES (7, 'nope')";
        Assert.ThrowsAny<Exception>(() => insert.ExecuteNonQuery());

        reader.Close();
        writer.Close();
    }

    [Fact]
    public void Provider_ReadOnlyConnectionReopened_SeesRowsWrittenInBetween()
    {
        var path = Seed("provider-fresh", singleFile: false, out var password);

        using var writer = new SharpCoreDBConnection($"Path={path};Password={password}");
        writer.Open();

        using (var reader = new SharpCoreDBConnection($"Path={path};Password={password};ReadOnly=true"))
        {
            reader.Open();
            using var first = reader.CreateCommand();
            first.CommandText = "SELECT COUNT(*) FROM notes";
            Assert.Equal(1L, Convert.ToInt64(first.ExecuteScalar()));
        }

        using (var insert = writer.CreateCommand())
        {
            insert.CommandText = "INSERT INTO notes (id, body) VALUES (2, 'later')";
            insert.ExecuteNonQuery();
        }

        // Read-only connections are not pooled: this open reads the data as it is now, not the snapshot the previous
        // read-only connection opened.
        using (var reader = new SharpCoreDBConnection($"Path={path};Password={password};ReadOnly=true"))
        {
            reader.Open();
            using var second = reader.CreateCommand();
            second.CommandText = "SELECT COUNT(*) FROM notes";
            Assert.Equal(2L, Convert.ToInt64(second.ExecuteScalar()));
        }

        writer.Close();
    }

    [Fact]
    public void Provider_TwoOpenReadOnlyConnections_HaveTheirOwnInstance()
    {
        var path = Seed("provider-two", singleFile: false, out var password);

        using var first = new SharpCoreDBConnection($"Path={path};Password={password};ReadOnly=true");
        first.Open();
        using var second = new SharpCoreDBConnection($"Path={path};Password={password};ReadOnly=true");
        second.Open();

        Assert.NotSame(first.DbInstance, second.DbInstance);

        // Closing one must not disturb the other.
        second.Close();
        using var command = first.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM notes";
        Assert.Equal(1L, Convert.ToInt64(command.ExecuteScalar()));

        first.Close();
    }

    [Fact]
    public void Provider_TwoReadWriteConnections_WithTheSamePassword_ShareOneInstanceAndSeeEachOther()
    {
        var path = Seed("provider-rw-pair", singleFile: false, out var password);

        using var first = new SharpCoreDBConnection($"Path={path};Password={password}");
        first.Open();
        using var second = new SharpCoreDBConnection($"Path={path};Password={password}");
        second.Open();

        // One writer instance per database: the second connection is a second handle on it, which is exactly why a write
        // through one is visible through the other without reopening anything.
        Assert.Same(first.DbInstance, second.DbInstance);

        using var insert = first.CreateCommand();
        insert.CommandText = "INSERT INTO notes (id, body) VALUES (2, 'seen by both')";
        insert.ExecuteNonQuery();

        using var read = second.CreateCommand();
        read.CommandText = "SELECT COUNT(*) FROM notes";
        Assert.Equal(2L, Convert.ToInt64(read.ExecuteScalar()));

        second.Close();
        first.Close();
    }

    [Fact]
    public void Provider_TwoReadWriteConnections_WithDifferentPasswords_IsRefused()
    {
        var path = Seed("provider-two-writers", singleFile: false, out var password);

        using var first = new SharpCoreDBConnection($"Path={path};Password={password}");
        first.Open();

        // A second writer on the same file is refused before it is created. The password differs only in case here, which
        // used to be accepted outright (GHSA-64x6-xm68-562m); a genuinely different password could not decrypt anyway,
        // and this guard is what makes "one writer per database per process" the rule rather than a side effect.
        using var second = new SharpCoreDBConnection($"Path={path};Password={password.ToUpperInvariant()}");
        var ex = Assert.ThrowsAny<Exception>(() => second.Open());
        Assert.Contains("one writer", ex.Message, StringComparison.OrdinalIgnoreCase);

        first.Close();
    }

    [Fact]
    public void ReadOnly_OpenWithoutSaltFile_IsRefusedInsteadOfWritingOne()
    {
        var path = Seed("no-salt", singleFile: false, out var password);
        File.Delete(Path.Combine(path, ".salt"));

        var ex = Assert.Throws<InvalidOperationException>(() => _factory.Create(path, password, isReadOnly: true));

        Assert.Contains(".salt", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(path, ".salt")), "a read-only open must not create the salt");
    }

    /// <summary>Every file under the database path with its length and content hash.</summary>
    private static Dictionary<string, string> Snapshot(string path)
    {
        var files = Directory.Exists(path) ? Directory.GetFiles(path, "*", SearchOption.AllDirectories) : [path];
        return files
            .ToDictionary(
                file => Path.GetRelativePath(path, file),
                file => $"{new FileInfo(file).Length}:{Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)))}");
    }
}
