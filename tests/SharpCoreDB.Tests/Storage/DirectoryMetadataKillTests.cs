// <copyright file="DirectoryMetadataKillTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Services.Cryptography;
using SharpCoreDB.Storage;

namespace SharpCoreDB.Tests.Storage;

/// <summary>
/// Issue #1289: directory storage used <see cref="File.WriteAllBytes(string, byte[])"/> for <c>meta.dat</c>, which
/// truncates the destination before writing it. A process killed in that window left <c>meta.dat</c> at 0 bytes and
/// the database could not be opened any more, even with the right password.
/// <para>
/// Acceptance invariants from the issue: I1 — after a kill during a prepared statement or DDL, the directory database
/// always opens with the right password; I2 — every row acknowledged before the kill is present and whole; I3 —
/// <c>meta.dat</c> is never seen empty or partly written. The child half is <see cref="DirectoryMetadataKillProbe"/>.
/// </para>
/// </summary>
public sealed class DirectoryMetadataKillTests : IDisposable
{
    private const string Password = "password";
    private const int DefaultRounds = 8;

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb_meta_kill_{Guid.NewGuid():N}");
    private readonly ServiceProvider _provider;
    private readonly DatabaseFactory _factory;
    private readonly ICryptoService _crypto;

    public DirectoryMetadataKillTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _provider = services.BuildServiceProvider();
        _factory = _provider.GetRequiredService<DatabaseFactory>();
        _crypto = _provider.GetRequiredService<ICryptoService>();
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        _provider.Dispose();
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }
        catch (IOException)
        {
            // cleanup best-effort
        }
    }

    private int Rounds =>
        int.TryParse(Environment.GetEnvironmentVariable("SCDB_META_KILL_ROUNDS"), out int parsed) && parsed > 0
            ? parsed
            : DefaultRounds;

    private string NewDatabasePath(string name)
    {
        var directory = Path.Combine(_root, name + "_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, "db");
    }

    private static ProcessStartInfo BuildProbeStartInfo(string mode, string path, string sentinel, string ackPath)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Environment.ProcessPath!,
            WorkingDirectory = Path.GetDirectoryName(Environment.ProcessPath!)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add("-filterVSTest");
        startInfo.ArgumentList.Add("FullyQualifiedName~DirectoryMetadataKillProbe");
        startInfo.Environment["SCDB_META_KILL_MODE"] = mode;
        startInfo.Environment["SCDB_META_KILL_PATH"] = path;
        startInfo.Environment["SCDB_META_KILL_SENTINEL"] = sentinel;
        startInfo.Environment["SCDB_META_KILL_ACK"] = ackPath;
        return startInfo;
    }

    private static bool WaitForSentinel(string sentinel, Process child, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout)
        {
            if (File.Exists(sentinel))
            {
                return true;
            }

            if (child.HasExited)
            {
                return File.Exists(sentinel);
            }

            Thread.Sleep(10);
        }

        return false;
    }

    private static List<long> ReadAcknowledgedIds(string ackPath)
    {
        var ids = new List<long>();
        if (!File.Exists(ackPath))
        {
            return ids;
        }

        var bytes = File.ReadAllBytes(ackPath);
        for (int offset = 0; offset + sizeof(long) <= bytes.Length; offset += sizeof(long))
        {
            ids.Add(BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(offset, sizeof(long))));
        }

        return ids;
    }

    private void KillWriterAfterRandomDelay(string mode, string path, string sentinel, string ackPath)
    {
        using var child = Process.Start(BuildProbeStartInfo(mode, path, sentinel, ackPath))!;
        var stdout = child.StandardOutput.ReadToEndAsync();
        var stderr = child.StandardError.ReadToEndAsync();
        if (!WaitForSentinel(sentinel, child, TimeSpan.FromSeconds(120)))
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                child.WaitForExit(120_000);
            }

            Assert.Fail(
                $"the {mode} probe never reached its write loop (exit {child.ExitCode}). " +
                $"stdout: {stdout.GetAwaiter().GetResult()} stderr: {stderr.GetAwaiter().GetResult()}");
        }

        Thread.Sleep(Random.Shared.Next(50, 400));
        if (child.HasExited)
        {
            Assert.Fail(
                $"the {mode} probe exited before it could be killed (exit {child.ExitCode}). " +
                $"stdout: {stdout.GetAwaiter().GetResult()} stderr: {stderr.GetAwaiter().GetResult()}");
        }

        child.Kill(entireProcessTree: true);
        Assert.True(child.WaitForExit(120_000), $"the {mode} probe did not end after Kill (exit not observed)");
    }

    [Fact]
    public void KillDuringPreparedInsert_AlwaysOpensAndKeepsAcknowledgedRows()
    {
        for (int round = 1; round <= Rounds; round++)
        {
            var path = NewDatabasePath($"prepared_{round}");
            var sentinel = Path.Combine(_root, $"prepared_{round}.ready");
            var ackPath = Path.Combine(_root, $"prepared_{round}.ack");

            KillWriterAfterRandomDelay("prepared", path, sentinel, ackPath);

            var metaPath = Path.Combine(path, "meta.dat");
            Assert.True(File.Exists(metaPath), $"round {round}: meta.dat is missing");
            Assert.True(new FileInfo(metaPath).Length > 0, $"round {round}: meta.dat is empty after the kill (I3)");

            var acked = ReadAcknowledgedIds(ackPath);
            Assert.NotEmpty(acked);
            Assert.Equal(Enumerable.Range(1, checked((int)acked.Count)).Select(i => (long)i), acked);
            var maxAcknowledged = acked[^1];

            // I1: the database opens with the right password.
            using var reopened = (Database)_factory.Create(path, Password);

            // I2: every acknowledged row is present and whole.
            var rows = reopened.ExecuteQuery("SELECT id, body FROM t", new Dictionary<string, object?>());
            var byId = rows.ToDictionary(
                row => Convert.ToInt64(row["id"], CultureInfo.InvariantCulture),
                row => Convert.ToString(row["body"], CultureInfo.InvariantCulture));
            for (long id = 1; id <= maxAcknowledged; id++)
            {
                Assert.True(byId.TryGetValue(id, out var body), $"round {round}: acknowledged row {id} is missing");
                Assert.Equal($"row {id}", body);
            }

            foreach (var (id, body) in byId)
            {
                Assert.Equal($"row {id}", body);
                Assert.True(id <= maxAcknowledged + 1, $"round {round}: unexpected row {id} (acknowledged up to {maxAcknowledged})");
            }
        }
    }

    [Fact]
    public void KillDuringCreateTable_AlwaysOpensAndKeepsSeededRows()
    {
        for (int round = 1; round <= Rounds; round++)
        {
            var path = NewDatabasePath($"create_{round}");
            var sentinel = Path.Combine(_root, $"create_{round}.ready");
            var ackPath = Path.Combine(_root, $"create_{round}.ack");

            KillWriterAfterRandomDelay("create", path, sentinel, ackPath);

            var metaPath = Path.Combine(path, "meta.dat");
            Assert.True(File.Exists(metaPath), $"round {round}: meta.dat is missing");
            Assert.True(new FileInfo(metaPath).Length > 0, $"round {round}: meta.dat is empty after the kill (I3)");

            // I1: the database opens with the right password.
            using var reopened = (Database)_factory.Create(path, Password);

            // I2: the rows acknowledged before the DDL loop are present and whole.
            var rows = reopened.ExecuteQuery("SELECT id, body FROM t", new Dictionary<string, object?>());
            Assert.Equal(3, rows.Count);
            for (int id = 1; id <= 3; id++)
            {
                var row = Assert.Single(rows, r => Convert.ToInt64(r["id"], CultureInfo.InvariantCulture) == id);
                Assert.Equal($"seed-{id}", Convert.ToString(row["body"], CultureInfo.InvariantCulture));
            }

            // Every table in the persisted schema is readable and the created tables form a contiguous prefix:
            // each CREATE TABLE saved the whole schema atomically, so no half-applied schema can survive the kill.
            var tables = reopened.GetTables().ToList();
            Assert.Contains(tables, table => string.Equals(table.Name, "t", StringComparison.OrdinalIgnoreCase));
            var createdNumbers = new List<int>();
            foreach (var table in tables)
            {
                var escaped = table.Name.Replace("\"", "\"\"", StringComparison.Ordinal);
                _ = reopened.ExecuteQuery($"SELECT COUNT(*) FROM \"{escaped}\"", new Dictionary<string, object?>());
                if (table.Name.Length > 1 && table.Name[0] == 't' && int.TryParse(table.Name[1..], out int number))
                {
                    createdNumbers.Add(number);
                }
            }

            createdNumbers.Sort();
            Assert.Equal(Enumerable.Range(1, createdNumbers.Count), createdNumbers);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpenDirectoryWithEmptyMetaDat_ReportsEmptyMetadata(bool noEncryptMode)
    {
        var path = NewDatabasePath($"empty_{noEncryptMode}");
        var config = new DatabaseConfig { NoEncryptMode = noEncryptMode };
        using (var db = (Database)_factory.Create(path, Password, config: config))
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, body TEXT)");
        }

        var metaPath = Path.Combine(path, "meta.dat");
        File.WriteAllBytes(metaPath, []);

        var exception = Record.Exception(() => _factory.Create(path, Password, config: config));

        Assert.NotNull(exception);
        Assert.Contains("meta.dat", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("empty", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("0 bytes", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PreparedInserts_DoNotRewriteMetadata_AndPreparedDdlPersistsTheSchema()
    {
        var path = NewDatabasePath("prepared_metadata");
        using (var db = (Database)_factory.Create(path, Password))
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, body TEXT)");
            var insert = db.Prepare("INSERT INTO t VALUES (@id, @body)");
            var afterCreate = db.MetadataSaveCount;

            for (long id = 1; id <= 25; id++)
            {
                db.ExecutePrepared(insert, new Dictionary<string, object?> { ["@id"] = id, ["@body"] = $"row {id}" });
            }

            db.ExecutePreparedAsync(insert, new Dictionary<string, object?> { ["@id"] = 26, ["@body"] = "row 26" })
                .GetAwaiter().GetResult();
            db.Flush();

            Assert.Equal(afterCreate, db.MetadataSaveCount);

            var create = db.Prepare("CREATE TABLE p (id INTEGER PRIMARY KEY, v TEXT)");
            db.ExecutePrepared(create, new Dictionary<string, object?>());
            Assert.True(db.MetadataSaveCount > afterCreate);
        }

        using var reopened = (Database)_factory.Create(path, Password);
        Assert.Equal(26, Convert.ToInt64(
            reopened.ExecuteQuery("SELECT COUNT(*) FROM t", new Dictionary<string, object?>()).Single().Values.First(),
            CultureInfo.InvariantCulture));
        Assert.Empty(reopened.ExecuteQuery("SELECT id, v FROM p", new Dictionary<string, object?>()));
    }

    [Fact]
    public void MetadataFile_IsReplacedAtomically_AndNeverObservedEmptyOrPartial()
    {
        var path = NewDatabasePath("atomic_meta");
        using var db = (Database)_factory.Create(path, Password);
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, body TEXT)");

        var metaPath = Path.Combine(path, "meta.dat");
        var key = _crypto.DeriveKey(Password, Convert.ToBase64String(File.ReadAllBytes(Path.Combine(path, ".salt"))));

        // Deterministic half of I3: replacement never writes through the destination. A reader that keeps the
        // old file open still sees the complete old bytes afterwards, while the path serves the new content.
        var target = Path.Combine(path, "atomic_target.dat");
        var storage = new SharpCoreDB.Services.Storage(_crypto, key, new DatabaseConfig(), null);
        storage.Write(target, "first-content");
        var firstBytes = File.ReadAllBytes(target);

        using (var held = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            storage.Write(target, "second-content");
            held.Position = 0;
            var heldBytes = new byte[held.Length];
            held.ReadExactly(heldBytes);
            Assert.Equal(firstBytes, heldBytes);
        }
        Assert.Equal("second-content", storage.Read(target));

        storage.Write(target, "third-content");
        Assert.Equal("third-content", storage.Read(target));
        var newBytes = File.ReadAllBytes(target);
        Assert.NotEmpty(newBytes);
        Assert.NotEqual(firstBytes, newBytes);
        var newPlaintext = Encoding.UTF8.GetString(_crypto.Decrypt(key, newBytes));
        Assert.Equal("third-content", newPlaintext);

        // Concurrent half of I3: a reader polling meta.dat while the writer replaces it many times must only ever
        // observe complete, decryptable metadata.
        var stop = new ManualResetEventSlim(false);
        var violations = new ConcurrentQueue<string>();
        var watcher = new Thread(() =>
        {
            while (!stop.IsSet)
            {
                try
                {
                    byte[] bytes;
                    using (var stream = new FileStream(metaPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        bytes = new byte[stream.Length];
                        stream.ReadExactly(bytes);
                    }

                    if (bytes.Length == 0)
                    {
                        violations.Enqueue("meta.dat was observed at 0 bytes");
                        continue;
                    }

                    try
                    {
                        var text = Encoding.UTF8.GetString(_crypto.Decrypt(key, bytes));
                        using var _ = JsonDocument.Parse(text);
                    }
                    catch (Exception ex) when (ex is JsonException or CryptographicException or ArgumentException)
                    {
                        violations.Enqueue($"meta.dat was observed partly written: {ex.GetType().Name}");
                    }
                }
                catch (FileNotFoundException)
                {
                    violations.Enqueue("meta.dat was observed missing");
                }
                catch (IOException ex)
                {
                    violations.Enqueue($"meta.dat read failed: {ex.Message}");
                }
            }
        });
        watcher.IsBackground = true;
        watcher.Start();
        try
        {
            for (int i = 0; i < 150; i++)
            {
                db.ForceSave();
            }

            for (int i = 0; i < 25; i++)
            {
                db.ExecuteSQL($"CREATE TABLE o{i} (id INTEGER PRIMARY KEY)");
            }
        }
        finally
        {
            stop.Set();
            watcher.Join();
        }

        Assert.Empty(violations);
    }

    [Fact]
    public void CreateTable_WithMetaDatHeldOpenByReader_SucceedsAndReaderKeepsOldBytes()
    {
        var path = NewDatabasePath("meta_reader");
        using (var db = (Database)_factory.Create(path, Password))
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY)");
            var metaPath = Path.Combine(path, "meta.dat");

            byte[] before;
            using (var reader = new FileStream(metaPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                before = new byte[reader.Length];
                reader.ReadExactly(before);

                // On Windows the rename cannot replace the open meta.dat; the ReplaceFile fallback must let the
                // CREATE TABLE complete without throwing while the reader stays on its old handle.
                db.ExecuteSQL("CREATE TABLE u (id INTEGER PRIMARY KEY)");

                reader.Position = 0;
                var after = new byte[reader.Length];
                reader.ReadExactly(after);
                Assert.Equal(before, after);
            }
        }

        using var reopened = (Database)_factory.Create(path, Password);
        Assert.Contains(reopened.GetTables(), table => string.Equals(table.Name, "u", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void OpeningDatabaseForWriting_RemovesStaleAtomicTemporaryFiles()
    {
        var path = NewDatabasePath("stale_temps");
        using (var db = (Database)_factory.Create(path, Password))
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY)");
        }

        var staleMeta = Path.Combine(path, $"meta.dat.{Guid.NewGuid():N}.tmp");
        var staleUsers = Path.Combine(path, $"users.json.{Guid.NewGuid():N}.tmp");
        var unrelatedTemp = Path.Combine(path, "notes.tmp");
        var unrelatedFile = Path.Combine(path, "notes.dat");
        var nonHexTemp = Path.Combine(path, $"meta.dat.{new string('z', 32)}.tmp");
        var noDotTemp = Path.Combine(path, $"x{Guid.NewGuid():N}.tmp");
        var shortTemp = Path.Combine(path, "meta.dat.tmp");
        foreach (var kept in new[] { staleMeta, staleUsers, unrelatedTemp, unrelatedFile, nonHexTemp, noDotTemp, shortTemp })
        {
            File.WriteAllText(kept, "stale");
        }

        using (var reopened = (Database)_factory.Create(path, Password))
        {
            Assert.Empty(reopened.ExecuteQuery("SELECT id FROM t", new Dictionary<string, object?>()));
            // Cleanup of a missing directory is a no-op and must not throw.
            SharpCoreDB.Services.AtomicFile.CleanupStaleTemporaryFiles(Path.Combine(path, "does-not-exist"));
        }

        Assert.False(File.Exists(staleMeta));
        Assert.False(File.Exists(staleUsers));
        foreach (var kept in new[] { unrelatedTemp, unrelatedFile, nonHexTemp, noDotTemp, shortTemp })
        {
            Assert.True(File.Exists(kept), $"cleanup must leave {Path.GetFileName(kept)} alone");
        }
    }

    [Fact]
    public void CreateTable_WithReaderBlockingDeleteSharing_FailsWithoutCorruptingMetadata()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var path = NewDatabasePath("meta_blocked");
        using (var db = (Database)_factory.Create(path, Password))
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY)");
            var metaPath = Path.Combine(path, "meta.dat");

            using (var reader = new FileStream(metaPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("CREATE TABLE blocked (id INTEGER PRIMARY KEY)"));
            }
        }

        using var reopened = (Database)_factory.Create(path, Password);
        Assert.Contains(reopened.GetTables(), table => string.Equals(table.Name, "t", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CryptoBootstrap_CreateAndRewrap_AreAtomic()
    {
        var policy = CryptoPolicy.For(AeadSuiteId.Aes256GcmV1).WithFormatV3();
        var options = new DatabaseOptions { StorageMode = StorageMode.Directory, CryptoPolicy = policy };
        var path = Path.Combine(_root, "crypto_rewrap");
        Directory.CreateDirectory(path);
        using (var seed = (Database)_factory.CreateWithOptions(path, "Old-Password-123!", options))
        {
            seed.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY)");
        }

        var second = (Database)_factory.CreateWithOptions(path, "Old-Password-123!", options);
        Assert.Empty(second.ExecuteQuery("SELECT * FROM t"));
        second.Dispose();

        var cryptoPath = Path.Combine(path, ".crypto");
        var original = File.ReadAllBytes(cryptoPath);
        Assert.NotEmpty(original);
        _ = CryptoBootstrap.Parse(original);

        var rotation = _factory.ChangePassword(path, "Old-Password-123!", "New-Password-456!", options: options);
        Assert.True(rotation.Success, rotation.ErrorMessage);

        var replaced = File.ReadAllBytes(cryptoPath);
        Assert.NotEmpty(replaced);
        Assert.NotEqual(original, replaced);
        _ = CryptoBootstrap.Parse(replaced);
        Assert.ThrowsAny<Exception>(() => _factory.CreateWithOptions(path, "Old-Password-123!", options));

        var reopened = _factory.CreateWithOptions(path, "New-Password-456!", options);
        try
        {
            Assert.Empty(reopened.ExecuteQuery("SELECT * FROM t"));
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }
}

/// <summary>
/// The child half of <see cref="DirectoryMetadataKillTests"/> (issue #1289): runs the reporter's prepared-insert or
/// CREATE TABLE loop and waits until the parent kills the process. Without the probe environment variables it is a
/// no-op, so an ordinary run of the suite is unaffected.
/// </summary>
public sealed class DirectoryMetadataKillProbe
{
    [Fact]
    public void RunTheWriteLoop_ThenWaitToBeKilled()
    {
        var mode = Environment.GetEnvironmentVariable("SCDB_META_KILL_MODE");
        var path = Environment.GetEnvironmentVariable("SCDB_META_KILL_PATH");
        var sentinel = Environment.GetEnvironmentVariable("SCDB_META_KILL_SENTINEL");
        var ackPath = Environment.GetEnvironmentVariable("SCDB_META_KILL_ACK");
        if (string.IsNullOrEmpty(mode) || string.IsNullOrEmpty(path) ||
            string.IsNullOrEmpty(sentinel) || string.IsNullOrEmpty(ackPath))
        {
            return;   // not the child process: nothing to do
        }

        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<DatabaseFactory>();
        using var db = (Database)factory.Create(path, "password");

        if (mode == "prepared")
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, body TEXT)");
            var insert = db.Prepare("INSERT INTO t VALUES (@id, @body)");
            using var ackStream = new FileStream(ackPath, FileMode.Create, FileAccess.Write, FileShare.Read, bufferSize: 0);

            Span<byte> idBuffer = stackalloc byte[sizeof(long)];
            for (long i = 1; ; i++)
            {
                db.ExecutePrepared(insert, new Dictionary<string, object?> { ["@id"] = i, ["@body"] = $"row {i}" });
                BinaryPrimitives.WriteInt64LittleEndian(idBuffer, i);
                ackStream.Write(idBuffer);
                ackStream.Flush();
                if (i == 1)
                {
                    // Signal only after the first acknowledged write so the kill can never
                    // race ahead of any ack on a slow CI worker (empty ack file).
                    File.WriteAllText(sentinel, "ready");
                }
            }
        }

        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, body TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'seed-1')");
        db.ExecuteSQL("INSERT INTO t VALUES (2, 'seed-2')");
        db.ExecuteSQL("INSERT INTO t VALUES (3, 'seed-3')");
        db.Flush();
        File.WriteAllText(sentinel, "ready");

        for (long i = 1; ; i++)
        {
            db.ExecuteSQL($"CREATE TABLE t{i} (id INTEGER PRIMARY KEY)");
        }
    }
}
