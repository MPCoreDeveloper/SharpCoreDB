// <copyright file="SingleFilePasswordEncryptionTests.cs" company="MPCoreDeveloper">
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
using Xunit;

/// <summary>
/// GHSA-86xv-48fp-47r6: a single-file database created with a password was written in plain text and opened with any
/// password, because <c>CreateSingleFileDatabase</c> copied the password into <c>EncryptionPassword</c> while
/// <c>EnableEncryption</c> stayed false. These tests scan the file for the marker and open it again with a wrong
/// password, which is the reporter's own case.
/// </summary>
public sealed class SingleFilePasswordEncryptionTests : IDisposable
{
    private const string Marker = "PLAINTEXTMARKER7f3a";

    private readonly DatabaseFactory _factory;
    private readonly string _root;

    public SingleFilePasswordEncryptionTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _root = Path.Combine(Path.GetTempPath(), $"SCDB_SingleFilePassword_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    private string CreateEncryptedDatabase()
    {
        var path = Path.Combine(_root, "app.scdb");
        var db = _factory.Create(path, "right-password");
        db.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT)");
        db.ExecuteSQL(
            "INSERT INTO notes (id, body) VALUES (@i, @b)",
            new Dictionary<string, object?> { ["@i"] = 1, ["@b"] = Marker });
        db.Flush();
        db.ForceSave();
        db.DisposeAsync().AsTask().GetAwaiter().GetResult();
        return path;
    }

    [Fact]
    public void Create_WithPassword_DoesNotWriteTheMarkerInPlaintext()
    {
        var path = CreateEncryptedDatabase();

        var bytes = File.ReadAllBytes(path);
        var text = Encoding.UTF8.GetString(bytes);

        Assert.True(
            text.Contains(Marker, StringComparison.Ordinal) is false,
            "the value is readable as plain text in the .scdb file (GHSA-86xv-48fp-47r6)");
    }

    [Fact]
    public void Open_WithWrongPassword_Fails()
    {
        var path = CreateEncryptedDatabase();

        // The failure surfaces as a crypto error whose type differs per platform (AuthenticationTagMismatchException on
        // Windows CI, "Failed to decrypt database metadata" elsewhere), so assert the outcome rather than the message.
        Assert.ThrowsAny<Exception>(() => _factory.Create(path, "WRONG-password"));

        // And the file is intact: the right password still reads the row.
        var db = _factory.Create(path, "right-password");
        try
        {
            var rows = db.ExecuteQuery("SELECT body FROM notes", new Dictionary<string, object?>());
            Assert.Equal(Marker, Convert.ToString(Assert.Single(rows)["body"]));
        }
        finally
        {
            db.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    [Fact]
    public void Open_WithTheRightPassword_ReadsTheRow()
    {
        var path = CreateEncryptedDatabase();

        var db = _factory.Create(path, "right-password");
        try
        {
            var rows = db.ExecuteQuery("SELECT body FROM notes", new Dictionary<string, object?>());
            Assert.Equal(Marker, Convert.ToString(Assert.Single(rows)["body"]));
        }
        finally
        {
            db.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    [Fact]
    public void Open_ExistingPlaintextFileWithPassword_IsRefusedWithAConvertibleMessage()
    {
        var path = Path.Combine(_root, "legacy.scdb");
        var config = new DatabaseConfig { NoEncryptMode = true };
        var db = _factory.Create(path, "ignored", false, config);
        db.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT)");
        db.ForceSave();
        db.DisposeAsync().AsTask().GetAwaiter().GetResult();

        var ex = Assert.Throws<InvalidOperationException>(() => _factory.Create(path, "some-password"));

        Assert.Contains("not encrypted", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("AllowPlaintextFileWithPassword", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Open_ExistingPlaintextFileWithPassword_IsAllowedWhenTheHostOptsIn()
    {
        var path = Path.Combine(_root, "optout.scdb");
        _factory.Create(path, "ignored", false, new DatabaseConfig { NoEncryptMode = true }).DisposeAsync().AsTask().GetAwaiter().GetResult();

        var options = DatabaseOptions.CreateSingleFileDefault();
        options.AllowPlaintextFileWithPassword = true;
        var db = _factory.CreateWithOptions(path, "any-password", options);

        Assert.NotNull(db);
        db.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
