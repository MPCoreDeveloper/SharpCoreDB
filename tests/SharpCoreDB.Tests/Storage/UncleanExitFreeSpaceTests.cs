// <copyright file="UncleanExitFreeSpaceTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Storage;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Storage;
using Xunit;

/// <summary>
/// A file left behind by a process that ended without closing it (killed, crashed, power lost) must not lose rows the
/// next time it is written. Single-file storage persists the block registry on its own timer and on every durable
/// write, but the free-space map only on a full flush, so such a file could reference pages that its map listed as free.
/// The next session then allocated those pages for a new block and overwrote live data: an encrypted file failed with
/// "The computed authentication tag did not match the input authentication tag" on the next read, DELETE or UPDATE of
/// that table. Opening the file now reserves every page the registry uses.
/// </summary>
public sealed class UncleanExitFreeSpaceTests : IDisposable
{
    private const string CustomersTable = "customers";
    private const int InitialRows = 2;
    private const int GrowthRows = 111;

    /// <summary>The database key phrase, generated per run so no credential sits in the source.</summary>
    private static readonly string KeyPhrase = Guid.NewGuid().ToString("N");

    private readonly List<string> _paths = [];

    /// <inheritdoc/>
    public void Dispose() => TempDatabaseFiles.DeleteAll(_paths);

    /// <summary>
    /// The exact on-disk state: a durable write persisted the registry with a relocated block, the map was not flushed,
    /// and the process ended. The next session's first allocation must not land on the relocated block.
    /// </summary>
    /// <param name="encrypted">Whether the file is encrypted.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SingleFileProvider_RegistryPersistedWithoutFreeSpaceMap_NewBlocksDoNotOverwriteLiveBlock(bool encrypted)
    {
        var path = NewPath(".scdb");
        var snapshot = NewPath(".scdb");
        var grown = Payload(10_000, seed: 7);

        using (var provider = SingleFileStorageProvider.Open(path, ProviderOptions(encrypted)))
        {
            await provider.WriteBlockAsync("table:t:data", Payload(100, seed: 1));
            await provider.FlushAsync();
        }

        using (var provider = SingleFileStorageProvider.Open(path, ProviderOptions(encrypted)))
        {
            // Growing the block moves it to new pages; the durable write persists the registry, not the map.
            await provider.WriteBlockAsync("table:t:data", grown);
            await provider.FlushPendingWritesAsync(flushToDisk: true);
            CopyWhileOpen(path, snapshot);
        }

        using (var provider = SingleFileStorageProvider.Open(snapshot, ProviderOptions(encrypted)))
        {
            Assert.Equal(grown, await provider.ReadBlockAsync("table:t:data"));

            await provider.WriteBlockAsync("table:u:columns", Payload(3_000, seed: 2));
            await provider.WriteBlockAsync("table:v:columns", Payload(3_000, seed: 3));
            await provider.FlushAsync();

            Assert.Equal(grown, await provider.ReadBlockAsync("table:t:data"));
        }

        using (var provider = SingleFileStorageProvider.Open(snapshot, ProviderOptions(encrypted)))
        {
            Assert.Equal(grown, await provider.ReadBlockAsync("table:t:data"));
            Assert.Equal(Payload(3_000, seed: 2), await provider.ReadBlockAsync("table:u:columns"));
            Assert.Equal(Payload(3_000, seed: 3), await provider.ReadBlockAsync("table:v:columns"));
        }
    }

    /// <summary>
    /// The same through SQL on both storage layouts: rows written by a session that never closed the database survive,
    /// and creating tables, writing and deleting in the next session leave them readable, also after a reopen.
    /// </summary>
    /// <param name="singleFile">Whether to use the single-file layout.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UncleanExit_ThenNewTablesAndDeletes_KeepRowsReadable(bool singleFile)
    {
        var path = NewPath(singleFile ? ".scdb" : string.Empty);
        var snapshot = NewPath(singleFile ? ".scdb" : string.Empty);
        var factory = CreateFactory();

        var db = Open(factory, path, singleFile);
        db.ExecuteSQL($"CREATE TABLE {CustomersTable} (id INTEGER PRIMARY KEY, name TEXT, email TEXT)");
        for (var i = 1; i <= InitialRows; i++)
        {
            db.ExecuteSQL($"INSERT INTO {CustomersTable} VALUES ({i}, 'name {i}', 'c{i}@example.com')");
        }

        Close(db);

        db = Open(factory, path, singleFile);
        for (var i = 100; i < 100 + GrowthRows; i++)
        {
            db.ExecuteSQL($"INSERT INTO {CustomersTable} VALUES ({i}, 'customer number {i} with a long name', 'customer{i}@example.com')");
        }

        // Copy the files while the database is still open, as a killed process leaves them, once they hold every row.
        TakeSnapshotWithAllRows(factory, path, snapshot, singleFile);
        Close(db);

        var reopened = Open(factory, snapshot, singleFile);
        reopened.ExecuteSQL("CREATE TABLE cust2 (id INTEGER PRIMARY KEY, name TEXT)");
        reopened.ExecuteSQL("CREATE TABLE ord2 (id INTEGER PRIMARY KEY, cust_id INTEGER, amount DECIMAL(10,2))");
        reopened.ExecuteSQL("INSERT INTO cust2 VALUES (1, 'x')");
        Assert.Equal(InitialRows + GrowthRows, CountRows(reopened, CustomersTable));
        reopened.ExecuteSQL($"DELETE FROM {CustomersTable} WHERE id >= 200");
        Assert.Equal(InitialRows + 100, CountRows(reopened, CustomersTable));
        Close(reopened);

        reopened = Open(factory, snapshot, singleFile);
        Assert.Equal(InitialRows + 100, CountRows(reopened, CustomersTable));
        Assert.Equal(1, CountRows(reopened, "cust2"));
        Close(reopened);
    }

    private static void TakeSnapshotWithAllRows(DatabaseFactory factory, string path, string snapshot, bool singleFile)
    {
        // The registry reaches the disk on its own timer, so wait until a copy holds every row. The copy is taken while
        // background writers may still run, so a copy torn by one of them is discarded and taken again.
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            DeleteCopy(snapshot);
            CopyWhileOpen(path, snapshot);
            if (SnapshotRowCount(factory, snapshot, singleFile) == InitialRows + GrowthRows ||
                stopwatch.Elapsed > TimeSpan.FromSeconds(15))
            {
                return;
            }

            Thread.Sleep(250);
        }
    }

    private static long SnapshotRowCount(DatabaseFactory factory, string snapshot, bool singleFile)
    {
        // Probe a throw-away copy, so the snapshot itself is first opened by the session under test.
        var probe = snapshot + "-probe" + (singleFile ? ".scdb" : string.Empty);
        try
        {
            CopyWhileOpen(snapshot, probe);
            var db = Open(factory, probe, singleFile);
            try
            {
                return CountRows(db, CustomersTable);
            }
            finally
            {
                Close(db);
            }
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return -1;
        }
        catch (SharpCoreDB.Storage.Scdb.ScdbCorruptionException)
        {
            // A torn copy: the registry in it already points at a block version whose bytes were not copied.
            return -1;
        }
        finally
        {
            DeleteCopy(probe);
            DeleteCopy(probe + ".lock");
        }
    }

    private string NewPath(string extension)
    {
        var path = Path.Combine(Path.GetTempPath(), $"unclean_exit_{Guid.NewGuid():N}{extension}");
        _paths.Add(path);
        return path;
    }

    private static DatabaseOptions ProviderOptions(bool encrypted) => new()
    {
        StorageMode = StorageMode.SingleFile,
        PageSize = 4096,
        CreateImmediately = true,
        EnableMemoryMapping = false,
        EnableEncryption = encrypted,
        EncryptionPassword = encrypted ? KeyPhrase : null,
        FileShareMode = FileShare.ReadWrite,
    };

    private static byte[] Payload(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static DatabaseFactory CreateFactory()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        return services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
    }

    private static IDatabase Open(DatabaseFactory factory, string path, bool singleFile) => singleFile
        ? factory.CreateWithOptions(path, KeyPhrase, DatabaseOptions.CreateSingleFileDefault())
        : factory.Create(path, KeyPhrase);

    private static void Close(IDatabase db) => (db as IDisposable)?.Dispose();

    private static long CountRows(IDatabase db, string table)
    {
        var rows = db.ExecuteQuery($"SELECT COUNT(*) AS c FROM {table}");
        return Convert.ToInt64(rows[0]["c"], System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Copies a database file or directory that another handle still has open for writing.</summary>
    private static void CopyWhileOpen(string source, string destination)
    {
        if (Directory.Exists(source))
        {
            Directory.CreateDirectory(destination);
            foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(destination, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                CopyFileWhileOpen(file, target);
            }

            return;
        }

        CopyFileWhileOpen(source, destination);
    }

    private static void CopyFileWhileOpen(string source, string destination)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
    }

    private static void DeleteCopy(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
        else if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
}
