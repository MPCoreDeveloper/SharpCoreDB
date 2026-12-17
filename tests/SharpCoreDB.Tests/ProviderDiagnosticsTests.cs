// <copyright file="ProviderDiagnosticsTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests;

using System;
using System.IO;
using System.Text;
using SharpCoreDB.Data.Provider;
using SharpCoreDB.Storage;
using Xunit;

/// <summary>
/// Issue #676 items 3, 4 and 5: a tool has to be able to tell failures apart, recognise a database before opening it, and
/// rely on a written-down read-only guarantee.
/// </summary>
public sealed class ProviderDiagnosticsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_Diagnostics_{Guid.NewGuid():N}");

    public ProviderDiagnosticsTests() => Directory.CreateDirectory(_root);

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
            // A leftover temp directory is not a test result.
        }
    }

    private static void Run(SharpCoreDBConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>Creates a protected single-file database with one row.</summary>
    private string CreateProtectedDatabase(string password = "secret-password")
    {
        var path = Path.Combine(_root, "protected.scdb");
        using (var connection = new SharpCoreDBConnection($"Path={path};Password={password}"))
        {
            connection.Open();
            Run(connection, "CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT)");
            Run(connection, "INSERT INTO notes VALUES (1, 'kept')");
        }

        return path;
    }

    [Fact]
    public void Open_ProtectedDatabaseWithoutPassword_ReportsPasswordRequired()
    {
        var path = CreateProtectedDatabase();

        using var connection = new SharpCoreDBConnection($"Path={path}");
        var exception = Assert.Throws<SharpCoreDBException>(() => connection.Open());

        Assert.Equal(SharpCoreDBErrorCode.PasswordRequired, exception.Code);
    }

    [Fact]
    public void Open_ProtectedDatabaseWithWrongPassword_ReportsPasswordIncorrect()
    {
        var path = CreateProtectedDatabase();

        using var connection = new SharpCoreDBConnection($"Path={path};Password=not-the-password");
        var exception = Assert.Throws<SharpCoreDBException>(() => connection.Open());

        Assert.Equal(SharpCoreDBErrorCode.PasswordIncorrect, exception.Code);
    }

    [Fact]
    public void Open_PlainTextFile_ReportsNotADatabase()
    {
        var path = Path.Combine(_root, "notes.txt");
        File.WriteAllText(path, "this is not a database");

        using var connection = new SharpCoreDBConnection($"Path={path};Password=secret-password");
        var exception = Assert.Throws<SharpCoreDBException>(() => connection.Open());

        Assert.Equal(SharpCoreDBErrorCode.NotADatabase, exception.Code);
        Assert.Contains("not a SharpCoreDB database", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Open_DirectoryWithoutMetadata_CreatesTheDatabaseThere()
    {
        // A directory without meta.dat is a database in progress, not a foreign path: the engine creates the directory on
        // a read-write open and writes the metadata with the first save, so a second open of the path it just made must
        // still work (that is the shape a pool or a tool sees).
        var path = Path.Combine(_root, "fresh-directory");
        Directory.CreateDirectory(path);
        File.WriteAllBytes(Path.Combine(path, ".salt"), new byte[32]);

        using var connection = new SharpCoreDBConnection($"Path={path};Password=secret-password");
        connection.Open();
        Run(connection, "CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT)");

        Assert.Equal(System.Data.ConnectionState.Open, connection.State);
    }

    [Fact]
    public void Identify_DirectoryWithoutMetadata_IsNotADatabaseYetButIsCreatable()
    {
        var path = Path.Combine(_root, "identified-fresh");
        Directory.CreateDirectory(path);

        var identity = DatabaseProbe.Identify(path);

        Assert.False(identity.IsDatabase);
        Assert.True(identity.MayCreate);
        Assert.Equal(DatabaseLayout.Directory, identity.Layout);
    }

    [Fact]
    public void Open_SecondWriterWithADifferentPassword_ReportsDatabaseInUse()
    {
        var path = CreateProtectedDatabase();

        using var first = new SharpCoreDBConnection($"Path={path};Password=secret-password");
        first.Open();

        using var second = new SharpCoreDBConnection($"Path={path};Password=SECRET-PASSWORD");
        var exception = Assert.Throws<SharpCoreDBException>(() => second.Open());

        Assert.Equal(SharpCoreDBErrorCode.DatabaseInUse, exception.Code);
    }

    [Fact]
    public void ExecuteNonQuery_OnAReadOnlyConnection_ReportsReadOnlyViolation()
    {
        var path = CreateProtectedDatabase();

        using var connection = new SharpCoreDBConnection($"Path={path};Password=secret-password;ReadOnly=true");
        connection.Open();

        var exception = Assert.Throws<SharpCoreDBException>(
            () => Run(connection, "INSERT INTO notes VALUES (2, 'refused')"));

        Assert.Equal(SharpCoreDBErrorCode.ReadOnlyViolation, exception.Code);
    }

    [Fact]
    public void Identify_EncryptedSingleFileDatabase_ReportsLayoutEncryptionAndVersion()
    {
        var path = CreateProtectedDatabase();

        var identity = DatabaseProbe.Identify(path);

        Assert.True(identity.IsDatabase);
        Assert.Equal(DatabaseLayout.SingleFile, identity.Layout);
        Assert.True(identity.IsEncrypted);
        Assert.Equal(2, identity.FormatVersion);
        Assert.True(identity.IsFormatVersionSupported);
    }

    [Fact]
    public void Identify_PlaintextFile_IsNotADatabaseAndSaysWhy()
    {
        var path = Path.Combine(_root, "plain.txt");
        File.WriteAllText(path, "hello");

        var identity = DatabaseProbe.Identify(path);

        Assert.False(identity.IsDatabase);
        Assert.Equal(DatabaseLayout.None, identity.Layout);
        Assert.False(string.IsNullOrWhiteSpace(identity.Detail));
    }

    [Fact]
    public void Identify_MissingPath_IsNotADatabase()
    {
        var identity = DatabaseProbe.Identify(Path.Combine(_root, "absent.scdb"));

        Assert.False(identity.IsDatabase);
        Assert.Contains("does not exist", identity.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Identify_DirectoryLayoutDatabase_ReportsTheDirectoryLayout()
    {
        var path = Path.Combine(_root, "directory-db");
        using (var connection = new SharpCoreDBConnection($"Path={path};Password=secret-password"))
        {
            connection.Open();
            Run(connection, "CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT)");
        }

        var identity = DatabaseProbe.Identify(path);

        Assert.True(identity.IsDatabase);
        Assert.Equal(DatabaseLayout.Directory, identity.Layout);
        Assert.True(identity.IsEncrypted);
        Assert.Null(identity.FormatVersion);
    }

    [Fact]
    public void Identify_DirectoryLayout_EncryptedFrameStartingWithBraceIsStillEncrypted()
    {
        // An encrypted metadata frame starts with a random 12-byte GCM nonce; 1 in 256 nonces starts
        // with '{' (0x7B). The probe must not mistake that ciphertext for plaintext JSON.
        var path = Path.Combine(_root, "directory-brace-frame");
        Directory.CreateDirectory(path);
        File.WriteAllBytes(
            Path.Combine(path, "meta.dat"),
            [(byte)'{', 0x9C, 0x7F, 0x00, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0xAA, 0xBB, 0xCC]);

        var identity = DatabaseProbe.Identify(path);

        Assert.True(identity.IsDatabase);
        Assert.Equal(DatabaseLayout.Directory, identity.Layout);
        Assert.True(identity.IsEncrypted);
    }

    [Fact]
    public void Identify_DirectoryLayout_PlaintextJsonMetadataIsReportedUnencrypted()
    {
        var path = Path.Combine(_root, "directory-plain-json");
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "meta.dat"), "{\"Tables\":[]}");

        var identity = DatabaseProbe.Identify(path);

        Assert.True(identity.IsDatabase);
        Assert.Equal(DatabaseLayout.Directory, identity.Layout);
        Assert.False(identity.IsEncrypted);
    }

    [Theory]
    [InlineData("{\"Tables\":[]}", true)]
    [InlineData("{}", true)]
    [InlineData("{ }", true)]
    [InlineData(" \t\r\n{\"a\":1}", true)]
    [InlineData("\uFEFF{\"a\":1}", true)]
    [InlineData("{\"a\" : 1}", true)]
    [InlineData("{\"a\\\"b\":1}", true)]
    [InlineData("", false)]
    [InlineData("{", false)]
    [InlineData("{   ", false)]
    [InlineData("{x", false)]
    [InlineData("[\"a\"]", false)]
    [InlineData("{\"a", false)]
    [InlineData("{\"a\"", false)]
    [InlineData("{\"a\" : ", true)]
    [InlineData("{\"a\",1}", false)]
    [InlineData("{\"a\\", false)]
    [InlineData("{\"a\u0001b\":1}", false)]
    public void LooksLikeJsonObjectPrefix_RequiresJsonObjectKeyOrEmptyObject(string text, bool expected)
    {
        Assert.Equal(expected, DatabaseProbe.LooksLikeJsonObjectPrefix(Encoding.UTF8.GetBytes(text)));
    }

    [Fact]
    public void Identify_LeavesTheDatabaseUntouched()
    {
        var path = CreateProtectedDatabase();
        var before = new FileInfo(path);
        var length = before.Length;
        var writtenAt = before.LastWriteTimeUtc;
        var lockExisted = File.Exists(path + ".lock");

        var identity = DatabaseProbe.Identify(path);

        Assert.True(identity.IsDatabase);
        var after = new FileInfo(path);
        Assert.Equal(length, after.Length);
        Assert.Equal(writtenAt, after.LastWriteTimeUtc);
        Assert.Equal(lockExisted, File.Exists(path + ".lock"));
    }
}
