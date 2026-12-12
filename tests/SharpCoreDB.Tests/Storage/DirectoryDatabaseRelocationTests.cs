// <copyright file="DirectoryDatabaseRelocationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Storage;

using System;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// A directory database keeps its rows when its folder moves or is copied somewhere else.
/// <para>
/// Copying the folder is the ordinary way to move or back up a multi-file database — Explorer, <c>xcopy</c>, a restore
/// onto another machine — and the table data files belong to the directory you actually open. Metadata used to record an
/// <b>absolute</b> data-file path per table, so every copy reported its tables and returned zero rows: the schema pointed
/// at a location that no longer existed. That is a defect, not a property of the layout.
/// </para>
/// </summary>
public sealed class DirectoryDatabaseRelocationTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_Relocate_{Guid.NewGuid():N}");

    public DirectoryDatabaseRelocationTests()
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
    public void DirectoryDatabase_PersistsItsDataFilesByFileName()
    {
        var path = Path.Combine(_root, "original");
        var database = (Database)_factory.Create(path, "pw");
        try
        {
            database.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT)");

            // The metadata describes the database, not the folder it was created in — a bare file name, resolved against
            // whichever directory is opened. An absolute path is what used to pin a database to one location.
            Assert.Equal("notes.dat", database.GetPersistedDataFile("notes"));
        }
        finally
        {
            (database as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void DirectoryDatabase_AfterItsFolderIsCopiedElsewhere_StillReturnsItsRows()
    {
        var original = Path.Combine(_root, "original");
        Seed(original);

        // Exactly what Explorer or xcopy does: the files, and nothing else.
        var copy = Path.Combine(_root, "restored");
        CopyDirectory(original, copy);

        Assert.Equal(2, CountRows(copy));

        // Both copies are independent and each reads the data file in its own directory.
        Assert.Equal(2, CountRows(original));
        Assert.Equal(2, CountRows(copy));
    }

    [Fact]
    public void DirectoryDatabase_AfterItsFolderIsMoved_StillReturnsItsRows()
    {
        var original = Path.Combine(_root, "original");
        Seed(original);

        var moved = Path.Combine(_root, "moved");
        Directory.Move(original, moved);

        Assert.Equal(2, CountRows(moved));
    }

    [Fact]
    public void DirectoryDatabase_AfterItsFolderIsCopiedElsewhere_DoesNotWriteIntoTheOriginal()
    {
        var original = Path.Combine(_root, "original");
        Seed(original);

        var copy = Path.Combine(_root, "restored");
        CopyDirectory(original, copy);

        // The constraint catalogue was never the problem — it has to keep working on the copy too.
        var database = _factory.Create(copy, "pw");
        try
        {
            Assert.ThrowsAny<Exception>(() => database.ExecuteSQL("INSERT INTO notes (id, body) VALUES (99, '')"));
            database.ExecuteSQL("INSERT INTO notes (id, body) VALUES (99, 'allowed')");
        }
        finally
        {
            (database as IDisposable)?.Dispose();
        }

        Assert.Equal(3, CountRows(copy));

        // The copy writes into its OWN data file. Before this case, a write through the copy landed in the original's
        // file, because metadata recorded the absolute path from CREATE time — so the two databases shared one table.
        Assert.Equal(2, CountRows(original));
    }

    [Fact]
    public void DirectoryDatabase_RecordedPathOutsideTheOpenedDirectory_IsNotFollowed()
    {
        // A recorded data-file path is metadata, and metadata can name anything. Before this case the engine chose
        // between the folder it opened and the recorded path with File.Exists, and preferred the recorded path when
        // only that one existed: a copy read a file outside its own folder, and the two probes were a filesystem
        // oracle — a way to ask whether any path on the box exists.
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        var outsideDataFile = Path.Combine(outside, "notes.dat");
        File.WriteAllText(outsideDataFile, "not a table");

        var path = Path.Combine(_root, "db");
        var database = (Database)_factory.Create(path, "pw");
        try
        {
            Assert.Equal(Path.Combine(path, "notes.dat"), database.ResolveDataFilePath(outsideDataFile));
        }
        finally
        {
            (database as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void DirectoryDatabase_RecordedAbsolutePathInsideTheOpenedDirectory_ResolvesToTheSameFile()
    {
        // The form an older build wrote: an absolute path. The file sits in the folder that is opened, so the
        // resolved path is the same file under the opened directory.
        var path = Path.Combine(_root, "legacy");
        var database = (Database)_factory.Create(path, "pw");
        try
        {
            var recorded = Path.Combine(path, "notes.dat");

            Assert.Equal(Path.Combine(path, "notes.dat"), database.ResolveDataFilePath(recorded));
        }
        finally
        {
            (database as IDisposable)?.Dispose();
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        }
    }

    private void Seed(string path)
    {
        var database = _factory.Create(path, "pw");
        try
        {
            database.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT CHECK (length(body) > 0))");
            database.ExecuteSQL("INSERT INTO notes (id, body) VALUES (1, 'first')");
            database.ExecuteSQL("INSERT INTO notes (id, body) VALUES (2, 'second')");
            database.Flush();
        }
        finally
        {
            (database as IDisposable)?.Dispose();
        }
    }

    private int CountRows(string path)
    {
        var database = _factory.Create(path, "pw");
        try
        {
            return database.ExecuteQuery("SELECT id, body FROM notes").Count;
        }
        finally
        {
            (database as IDisposable)?.Dispose();
        }
    }
}
