// <copyright file="SingleFileUserStoreTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Storage;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Storage.Scdb;
using Xunit;

/// <summary>
/// A single-file database has a user store too: <c>CreateUser</c>/<c>Login</c> work there exactly as they do in directory
/// storage, the users survive a reopen and a password change, they are stored inside the file (so the file's encryption
/// covers them), and a migration carries them across in either direction.
/// </summary>
public sealed class SingleFileUserStoreTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_Users_{Guid.NewGuid():N}");

    public SingleFileUserStoreTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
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
        catch (IOException)
        {
            // Best-effort cleanup of a temp directory.
        }
    }

    [Fact]
    public void CreateUser_OnSingleFile_LoginsAfterAReopen()
    {
        using (var database = Open(Path.Combine(_root, "app.scdb")))
        {
            database.CreateUser("alice", "secret");
        }

        // A second handle — the shape a server or a studio uses — sees the same users.
        using var reopened = Open(Path.Combine(_root, "app.scdb"));
        Assert.True(reopened.Login("alice", "secret"));
        Assert.False(reopened.Login("alice", "wrong"));
        Assert.False(reopened.Login("nobody", "secret"));
    }

    [Fact]
    public void CreateUser_OnSingleFile_KeepsWorkingAfterAPasswordChange()
    {
        var path = Path.Combine(_root, "secured.scdb");

        using (var database = OpenEncrypted(path, "old-password"))
        {
            database.CreateUser("alice", "secret");
        }

        Assert.True(_factory.ChangePassword(path, "old-password", "new-password").Success);

        // The password change re-wraps the data key, so the block — and the users in it — are still readable.
        using var reopened = Open(path, "new-password");
        Assert.True(reopened.Login("alice", "secret"));
    }

    [Fact]
    public void UserStore_OnAnEncryptedSingleFile_IsNotStoredInPlaintext()
    {
        var path = Path.Combine(_root, "secret.scdb");

        using (var database = OpenEncrypted(path, "pw"))
        {
            database.CreateUser("alice", "secret");
        }

        // The store lives in the sys:users block, under the same full-file encryption as the rest of the file: neither a
        // user name nor the derived key may appear in the bytes on disk.
        var bytes = File.ReadAllBytes(path);
        var text = Encoding.UTF8.GetString(bytes);
        Assert.DoesNotContain("alice", text, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("directory-to-single-file")]
    [InlineData("single-file-to-directory")]
    public async Task Migration_CarriesTheUserStore(string direction)
    {
        var sourcePath = Path.Combine(_root, direction + "-source");
        var targetPath = Path.Combine(_root, direction + "-target");

        if (direction == "single-file-to-directory")
        {
            sourcePath += ".scdb";
        }
        else
        {
            targetPath += ".scdb";
        }

        using (var source = Open(sourcePath, "source-pw"))
        {
            source.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT)");
            source.ExecuteSQL("INSERT INTO notes (id, body) VALUES (1, 'first')");
            source.CreateUser("alice", "secret");
        }

        using (var migrator = new ScdbMigrator(sourcePath, targetPath, "source-pw", "target-pw"))
        {
            var result = await migrator.MigrateAsync(new MigrationOptions { CreateBackup = false });
            Assert.True(result.Success, result.ErrorMessage);
        }

        using var target = Open(targetPath, "target-pw");
        Assert.True(target.Login("alice", "secret"));
        Assert.Equal("first", Convert.ToString(Assert.Single(target.ExecuteQuery("SELECT body FROM notes"))["body"]));
    }

    /// <summary>Opens a database handle that can be closed deterministically.</summary>
    private Handle Open(string path, string password = "pw") => new(_factory.Create(path, password));

    /// <summary>Opens an encrypted single-file database (encryption is off by default for a new <c>.scdb</c>).</summary>
    private Handle OpenEncrypted(string path, string password)
    {
        var options = DatabaseOptions.CreateSingleFileDefault(enableEncryption: true);
        options.EncryptionPassword = password;
        return new Handle(_factory.CreateWithOptions(path, password, options));
    }

    /// <summary>
    /// A database handle that can be closed deterministically — <see cref="IDatabase"/> itself is not declared
    /// <see cref="IDisposable"/>, but every implementation is.
    /// </summary>
    private sealed class Handle(IDatabase database) : IDisposable
    {
        private readonly IDatabase database = database;

        internal void ExecuteSQL(string sql) => this.database.ExecuteSQL(sql);

        internal List<Dictionary<string, object>> ExecuteQuery(string sql) => this.database.ExecuteQuery(sql);

        internal void CreateUser(string username, string password) => this.database.CreateUser(username, password);

        internal bool Login(string username, string password) => this.database.Login(username, password);

        public void Dispose() => (this.database as IDisposable)?.Dispose();
    }
}
