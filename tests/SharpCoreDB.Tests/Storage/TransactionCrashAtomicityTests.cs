// <copyright file="TransactionCrashAtomicityTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using SharpCoreDB.Constants;
using SharpCoreDB.Data.Provider;
using SharpCoreDB.Services;
using SharpCoreDB.Storage;

namespace SharpCoreDB.Tests.Storage;

/// <summary>
/// Issue #930: a process kill during a transaction could destroy data on both layouts.
/// <list type="bullet">
/// <item>Single-file: the pre-transaction image was written under its final name, so a kill during the copy left a
/// fragment there and the next open copied that fragment over the good database. The image is now a page log, written
/// entry by entry with each entry flushed before the write it protects, and a 2.3.20 whole-file image is only restored
/// when it is a complete database file.</item>
/// <item>Directory: the storage commit and the deletion of <c>batch.undo</c> were two steps, so a kill in between left
/// a committed transaction's inserts behind a journal that the next open tombstoned (the report's "counter 17, log
/// rows 16"). The commit now has one point — <c>batch.commit</c>, whose end marker decides whether the transaction
/// committed — and a committed transaction's journal is deleted, never replayed.</item>
/// </list>
/// <para>
/// These tests pin the two mechanisms deterministically, each with the case that failed before the fix; the reporter's
/// random-kill loop is the same scenario run repeatedly against both layouts.
/// </para>
/// </summary>
public sealed class TransactionCrashAtomicityTests : IDisposable
{
    private const string Password = "crash-atomicity-password";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb_tx_atomicity_{Guid.NewGuid():N}");

    public TransactionCrashAtomicityTests() => Directory.CreateDirectory(_root);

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
            // cleanup best-effort
        }
    }

    private string SingleFilePath => Path.Combine(_root, "bank.scdb");

    private string DirectoryPath => Path.Combine(_root, "dirbank");

    private static SharpCoreDBConnection Open(string path)
    {
        var connection = new SharpCoreDBConnection($"Path={path};Password={Password}");
        connection.Open();
        return connection;
    }

    private static void Exec(SharpCoreDBConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static long Scalar(SharpCoreDBConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static void Seed(SharpCoreDBConnection connection)
    {
        Exec(connection, "CREATE TABLE acc (id INTEGER PRIMARY KEY, n INTEGER)");
        Exec(connection, "INSERT INTO acc (id, n) VALUES (1, 100)");
    }

    /// <summary>Offset of the first record in a table data file: the encrypted files carry an 8-byte magic first.</summary>
    /// <param name="dataFile">The table's <c>.dat</c> file.</param>
    /// <returns>The offset of the first record's 4-byte length prefix.</returns>
    private static long FirstRecordOffset(string dataFile)
    {
        using var stream = new FileStream(dataFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var magic = new byte[PersistenceConstants.EncryptedTableMagicLength];
        if (stream.Read(magic) != magic.Length)
        {
            return 0;
        }

        return magic.AsSpan().SequenceEqual(PersistenceConstants.EncryptedTableMagic) ? magic.Length : 0;
    }

    [Fact]
    public void APartialWholeFileImageBesideTheDatabase_IsDiscarded_TheDatabaseStillOpens()
    {
        using (var connection = Open(SingleFilePath))
        {
            Seed(connection);
        }

        // What a kill during the 2.3.20 image copy left behind: a fragment under the final name. The next open copied it
        // over the good database and the database could not be opened again (the report's "no such table: acc").
        File.WriteAllBytes(SingleFilePath + ".txn.bak", new byte[4096]);

        using var reopened = Open(SingleFilePath);

        Assert.Equal(1L, Scalar(reopened, "SELECT COUNT(*) FROM acc"));
        Assert.Equal(100L, Scalar(reopened, "SELECT n FROM acc WHERE id = 1"));
        Assert.False(File.Exists(SingleFilePath + ".txn.bak"));
    }

    [Fact]
    public void ACompleteWholeFileImage_IsStillRestored()
    {
        using (var connection = Open(SingleFilePath))
        {
            Seed(connection);
        }

        byte[] beforeTransaction = File.ReadAllBytes(SingleFilePath);

        using (var connection = Open(SingleFilePath))
        {
            Exec(connection, "INSERT INTO acc (id, n) VALUES (2, 200)");
        }

        // A 2.3.20 image written by a process that was then killed: the whole database as it was when the transaction
        // began, beside the file its transaction has already written. Restoring it is still the right answer — the
        // uncommitted transaction is undone as a whole.
        File.WriteAllBytes(SingleFilePath + ".txn.bak", beforeTransaction);

        using var reopened = Open(SingleFilePath);

        Assert.Equal(1L, Scalar(reopened, "SELECT COUNT(*) FROM acc"));
        Assert.False(File.Exists(SingleFilePath + ".txn.bak"));
        Assert.False(
            File.Exists(SingleFilePath + TransactionUndoLog.RestoreBackupSuffix),
            "a successful restore must not leave its copy of the replaced database behind");
    }

    [Fact]
    public void APartialWholeFileImageWithAValidHeader_IsRolledBack_TheDatabaseStillOpens()
    {
        var random = new Random(932);
        using (var connection = Open(SingleFilePath))
        {
            Seed(connection);
            Exec(connection, "CREATE TABLE ballast (id INTEGER PRIMARY KEY, payload TEXT)");
            Exec(connection, "BEGIN");
            for (int i = 1; i <= 300; i++)
            {
                var payload = Convert.ToHexString(
                    Enumerable.Range(0, 256).Select(_ => (byte)random.Next(256)).ToArray());
                Exec(connection, $"INSERT INTO ballast (id, payload) VALUES ({i}, '{payload}')");
            }

            Exec(connection, "COMMIT");
        }

        // What the published 2.3.20 left behind when its image copy was killed: a prefix of the database file. Its
        // header is valid (the header comes first), its last blocks are not there — the reporter's 26 MB database next
        // to a 1.1 MB image.
        byte[] database = File.ReadAllBytes(SingleFilePath);
        Assert.True(database.Length > 64 * 1024, $"the fixture database is too small: {database.Length} bytes");
        byte[] fragment = database[..(database.Length * 6 / 10)];
        File.WriteAllBytes(SingleFilePath + ".txn.bak", fragment);

        using (var connection = Open(SingleFilePath))
        {
            Assert.Equal(300L, Scalar(connection, "SELECT COUNT(*) FROM ballast"));
            Assert.Equal(1L, Scalar(connection, "SELECT COUNT(*) FROM acc"));
        }

        Assert.False(File.Exists(SingleFilePath + ".txn.bak"));
        Assert.False(
            File.Exists(SingleFilePath + TransactionUndoLog.RestoreBackupSuffix),
            "the copy the restore kept of the replaced database was never removed");
    }

    [Fact]
    public void BetweenTransactions_TheLogHoldsNothing_AndTheFileIsGoneAfterClose()
    {
        using (var connection = Open(SingleFilePath))
        {
            Seed(connection);
            Exec(connection, "BEGIN");
            Exec(connection, "UPDATE acc SET n = 5 WHERE id = 1");

            // Issue #995: the provider no longer flushes inside an open transaction (that per-statement flush drained the
            // directory savepoint's buffers). The write is forced here so this test still exercises the page log of
            // #930: the pre-images are logged when the write lands.
            connection.DbInstance!.Flush();

            // Inside the transaction the log holds the pre-images of the pages the UPDATE moved.
            Assert.True(new FileInfo(SingleFilePath + ".txn.bak").Length > 28);

            Exec(connection, "COMMIT");

            // The log file is reused, not deleted, so it is still there — with nothing in it to undo.
            string logPath = SingleFilePath + ".txn.bak";
            Assert.True(!File.Exists(logPath) || new FileInfo(logPath).Length == 0);
        }

        // A cleanly closed database leaves no log behind (issue #930: the per-transaction create/delete is gone).
        Assert.False(File.Exists(SingleFilePath + ".txn.bak"));

        using var reopened = Open(SingleFilePath);
        Assert.Equal(5L, Scalar(reopened, "SELECT n FROM acc WHERE id = 1"));
    }

    [Fact]
    public void AOneRowTransaction_LogsOnlyThePagesItChanged()
    {
        var random = new Random(930);
        using (var connection = Open(SingleFilePath))
        {
            Exec(connection, "CREATE TABLE big (id INTEGER PRIMARY KEY, payload TEXT)");
            Exec(connection, "BEGIN");
            for (int i = 1; i <= 1200; i++)
            {
                // Random payload: incompressible, so the file really holds this many bytes.
                var payload = Convert.ToHexString(
                    Enumerable.Range(0, 256).Select(_ => (byte)random.Next(256)).ToArray());
                Exec(connection, $"INSERT INTO big (id, payload) VALUES ({i}, '{payload}')");
                if (i % 100 == 0)
                {
                    Exec(connection, "COMMIT");
                    Exec(connection, "BEGIN");
                }
            }

            Exec(connection, "COMMIT");
        }

        long databaseSize = new FileInfo(SingleFilePath).Length;
        Assert.True(
            databaseSize > 512 * 1024,
            $"the fixture database is too small to tell a page log from a copy: {databaseSize} bytes");

        using (var connection = Open(SingleFilePath))
        {
            Exec(connection, "BEGIN");
            Exec(connection, "UPDATE big SET payload = 'changed' WHERE id = 1");

            // Issue #995: the provider no longer flushes inside an open transaction — the write is forced so the log
            // size below still measures the pages this transaction moved.
            connection.DbInstance!.Flush();

            // 2.3.20 copied the whole file here (the report measured 27.7 ms for 6 MB against 5.7 ms before); a page log
            // holds the pages this one-row transaction moved and nothing else.
            long logSize = new FileInfo(SingleFilePath + ".txn.bak").Length;
            Assert.True(
                logSize < databaseSize / 4,
                $"the transaction's log is {logSize} bytes for a {databaseSize}-byte database — it is a copy, not an undo log");

            Exec(connection, "COMMIT");
        }

        Assert.False(File.Exists(SingleFilePath + ".txn.bak"));
    }

    private static SharpCoreDB.Services.Storage NewStorage() => new(new CryptoService(), new byte[32], config: null, pageCache: null);

    [Fact]
    public void ReplayCommitLog_FinishesTheCommitTheKillInterrupted()
    {
        var dataFile = Path.Combine(_root, "records.dat");
        var commitLog = Path.Combine(_root, PersistenceConstants.BatchCommitFileName);
        byte[] first = [1, 1, 1, 1];
        byte[] second = [2, 2, 2, 2];
        byte[] third = [3, 3, 3, 3];

        var storage = NewStorage();
        long firstOffset = storage.AppendBytes(dataFile, first);
        long secondOffset = storage.AppendBytes(dataFile, second);
        byte[] committed = File.ReadAllBytes(dataFile);
        byte[] updated = [9, 9, 9, 9];

        // A transaction: an append, an in-place overwrite and a tombstone, then its commit log is written and the
        // process is killed before the record file is flushed (issue #930: the commit had no single point, so half of
        // it could land).
        storage.BeginTransaction();
        storage.AppendBytes(dataFile, third);
        Assert.True(storage.OverwriteRecordAtSameLength(dataFile, secondOffset, updated));
        storage.BufferTombstoneForCommit(dataFile, firstOffset);
        storage.WriteCommitLog(commitLog);

        Assert.Equal(committed, File.ReadAllBytes(dataFile));
        byte[] logBytes = File.ReadAllBytes(commitLog);

        Assert.True(SharpCoreDB.Services.Storage.ReplayCommitLog(commitLog, _root));
        Assert.False(File.Exists(commitLog));

        // The commit log is idempotent: a kill during the replay itself repeats it without changing anything.
        File.WriteAllBytes(commitLog, logBytes);
        Assert.True(SharpCoreDB.Services.Storage.ReplayCommitLog(commitLog, _root));

        var reader = NewStorage();
        var records = reader.ReadAllRecords(dataFile).Select(record => record.Data).ToList();
        Assert.Equal(2, records.Count);
        Assert.Equal(updated, records[0]);
        Assert.Equal(third, records[1]);
    }

    [Fact]
    public void ReplayCommitLog_DiscardsALogWhoseEndMarkerNeverLanded()
    {
        var dataFile = Path.Combine(_root, "records.dat");
        var commitLog = Path.Combine(_root, PersistenceConstants.BatchCommitFileName);

        var storage = NewStorage();
        storage.AppendBytes(dataFile, [1, 1, 1, 1]);
        byte[] committed = File.ReadAllBytes(dataFile);

        storage.BeginTransaction();
        storage.AppendBytes(dataFile, [3, 3, 3, 3]);
        storage.WriteCommitLog(commitLog);

        // A kill inside the end marker: the write set is there, the commit is not.
        using (var log = new FileStream(commitLog, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            log.SetLength(log.Length - 5);
        }

        Assert.False(SharpCoreDB.Services.Storage.ReplayCommitLog(commitLog, _root));
        Assert.False(File.Exists(commitLog));
        Assert.Equal(committed, File.ReadAllBytes(dataFile));
    }

    [Fact]
    public void ACommittedCommitLogBesideTheUndoJournal_KeepsTheRows()
    {
        using (var connection = Open(DirectoryPath))
        {
            Seed(connection);
        }

        // The state a kill inside the commit left behind: the commit log with its end marker (the transaction
        // committed) beside the undo journal that names the row it inserted.
        string journalPath = Path.Combine(DirectoryPath, PersistenceConstants.BatchUndoFileName);
        string commitLogPath = Path.Combine(DirectoryPath, PersistenceConstants.BatchCommitFileName);
        long rowOffset = FirstRecordOffset(Path.Combine(DirectoryPath, "acc.dat"));
        File.WriteAllText(journalPath, $"SCDB-BATCH-UNDO-1\nacc.dat|{rowOffset}\n");
        NewStorage().WriteCommitLog(commitLogPath);

        using var reopened = Open(DirectoryPath);

        Assert.Equal(1L, Scalar(reopened, "SELECT COUNT(*) FROM acc"));
        Assert.False(File.Exists(journalPath));
        Assert.False(File.Exists(commitLogPath));
    }

    [Fact]
    public void AnUndoJournalWithoutACommitLog_StillUndoesTheRows()
    {
        using (var connection = Open(DirectoryPath))
        {
            Seed(connection);
        }

        // The same journal with no commit log: the transaction never committed, so its row is undone (issue #928).
        string journalPath = Path.Combine(DirectoryPath, PersistenceConstants.BatchUndoFileName);
        long rowOffset = FirstRecordOffset(Path.Combine(DirectoryPath, "acc.dat"));
        File.WriteAllText(journalPath, $"SCDB-BATCH-UNDO-1\nacc.dat|{rowOffset}\n");

        using var reopened = Open(DirectoryPath);

        Assert.Equal(0L, Scalar(reopened, "SELECT COUNT(*) FROM acc"));
        Assert.False(File.Exists(journalPath));
    }

    [Fact]
    public void AnAbandonedTransactionThatGrewTheFile_LeavesTheFileAtItsOldLength()
    {
        using (var connection = Open(SingleFilePath))
        {
            Exec(connection, "CREATE TABLE big (id INTEGER PRIMARY KEY, payload TEXT)");
        }

        long lengthBefore = new FileInfo(SingleFilePath).Length;

        byte[] logBytes;
        using (var connection = Open(SingleFilePath))
        {
            var random = new Random(931);
            Exec(connection, "BEGIN");
            for (int i = 1; i <= 200; i++)
            {
                var payload = Convert.ToHexString(
                    Enumerable.Range(0, 256).Select(_ => (byte)random.Next(256)).ToArray());
                Exec(connection, $"INSERT INTO big (id, payload) VALUES ({i}, '{payload}')");
            }

            // Issue #995: force the write into the page log (the provider no longer flushes inside a transaction).
            connection.DbInstance!.Flush();
            logBytes = ReadShared(SingleFilePath + ".txn.bak");
        }

        // Issue #1160: closing the connection rolls back and discards the image; put the captured image back to model
        // a process that was killed while the transaction was still open.
        File.WriteAllBytes(SingleFilePath + ".txn.bak", logBytes);
        Assert.True(File.Exists(SingleFilePath + ".txn.bak"), "the abandoned transaction left no log");

        using var reopened = Open(SingleFilePath);

        Assert.Equal(0L, Scalar(reopened, "SELECT COUNT(*) FROM big"));
        Assert.False(File.Exists(SingleFilePath + ".txn.bak"));
        Assert.Equal(lengthBefore, new FileInfo(SingleFilePath).Length);
    }

    private static byte[] ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    [Fact]
    public void TwoWritesToOnePageInATransaction_RestoreTheValueFromBeforeTheTransaction()
    {
        using (var connection = Open(SingleFilePath))
        {
            Seed(connection);
        }

        using (var connection = Open(SingleFilePath))
        {
            Exec(connection, "BEGIN");
            Exec(connection, "UPDATE acc SET n = 111 WHERE id = 1");
            Exec(connection, "UPDATE acc SET n = 222 WHERE id = 1");
            Exec(connection, "UPDATE acc SET n = 333 WHERE id = 1");
            // The process dies here: the page was written three times, the log holds the pre-image of the first write.
        }

        using var reopened = Open(SingleFilePath);

        // 100 — not 111, 222 or 333: a page is logged once per transaction, with what it held before the transaction.
        Assert.Equal(100L, Scalar(reopened, "SELECT n FROM acc WHERE id = 1"));
    }

    [Fact]
    public void RestoringTheSameLogTwice_LeavesTheSameDatabase()
    {
        using (var connection = Open(SingleFilePath))
        {
            Seed(connection);
        }

        byte[] log;
        using (var connection = Open(SingleFilePath))
        {
            Exec(connection, "BEGIN");
            Exec(connection, "UPDATE acc SET n = 0 WHERE id = 1");
            Exec(connection, "INSERT INTO acc (id, n) VALUES (2, 200)");
            connection.DbInstance!.Flush();
            log = ReadShared(SingleFilePath + ".txn.bak");
        }

        // Issue #1160: a closed connection discards the image; restore the captured image to model a killed process.
        File.WriteAllBytes(SingleFilePath + ".txn.bak", log);

        using (var connection = Open(SingleFilePath))
        {
            Assert.Equal(1L, Scalar(connection, "SELECT COUNT(*) FROM acc"));
        }

        // A kill during the restore leaves the log behind, so the next open restores it again: the second pass must be
        // harmless.
        File.WriteAllBytes(SingleFilePath + ".txn.bak", log);

        using var reopened = Open(SingleFilePath);

        Assert.Equal(1L, Scalar(reopened, "SELECT COUNT(*) FROM acc"));
        Assert.Equal(100L, Scalar(reopened, "SELECT n FROM acc WHERE id = 1"));
        Assert.False(File.Exists(SingleFilePath + ".txn.bak"));
    }

    [Fact]
    public void ARolledBackSingleFileTransaction_LeavesNoUndoWorkAndTheOldValue()
    {
        using (var connection = Open(SingleFilePath))
        {
            Seed(connection);
            Exec(connection, "BEGIN");
            Exec(connection, "UPDATE acc SET n = 0 WHERE id = 1");
            Exec(connection, "INSERT INTO acc (id, n) VALUES (2, 200)");
            Exec(connection, "ROLLBACK");

            // The log file is opened once per handle and reused, so it exists while the database is open — but a rolled
            // back transaction leaves nothing in it for the next open to undo (issue #930: the file is truncated instead
            // of deleted, which was the per-transaction cost the reporter's 6 MB measurement paid).
            string logPath = SingleFilePath + ".txn.bak";
            Assert.True(!File.Exists(logPath) || new FileInfo(logPath).Length == 0);
        }

        Assert.False(File.Exists(SingleFilePath + ".txn.bak"));

        using var reopened = Open(SingleFilePath);

        Assert.Equal(1L, Scalar(reopened, "SELECT COUNT(*) FROM acc"));
        Assert.Equal(100L, Scalar(reopened, "SELECT n FROM acc WHERE id = 1"));
    }

    [Fact]
    public void AReadOnlyOpenBesideAnUnfinishedLog_IsRefusedWithTheReason()
    {
        using (var connection = Open(SingleFilePath))
        {
            Seed(connection);
        }

        byte[] log;
        using (var connection = Open(SingleFilePath))
        {
            Exec(connection, "BEGIN");
            Exec(connection, "UPDATE acc SET n = 0 WHERE id = 1");
            connection.DbInstance!.Flush();
            log = ReadShared(SingleFilePath + ".txn.bak");
        }

        // Issue #1160: a closed connection discards the image; restore the captured image to model a killed process.
        File.WriteAllBytes(SingleFilePath + ".txn.bak", log);

        var readOnly = new SharpCoreDBConnection($"Path={SingleFilePath};Password={Password};ReadOnly=true");
        var error = Assert.ThrowsAny<Exception>(readOnly.Open);

        Assert.Contains("read-only open cannot restore it", error.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.True(
            File.Exists(SingleFilePath + ".txn.bak"),
            "the refused open must leave the log for the read-write open");
    }

    [Fact]
    public void ARolledBackTransaction_LeavesNoJournalAndNoCommitLog()
    {
        using (var connection = Open(DirectoryPath))
        {
            Seed(connection);
            Exec(connection, "BEGIN");
            Exec(connection, "UPDATE acc SET n = 0 WHERE id = 1");
            Exec(connection, "INSERT INTO acc (id, n) VALUES (2, 200)");
            Exec(connection, "ROLLBACK");

            Assert.False(File.Exists(Path.Combine(DirectoryPath, PersistenceConstants.BatchUndoFileName)));
            Assert.False(File.Exists(Path.Combine(DirectoryPath, PersistenceConstants.BatchCommitFileName)));
        }

        using var reopened = Open(DirectoryPath);

        Assert.Equal(1L, Scalar(reopened, "SELECT COUNT(*) FROM acc"));
        Assert.Equal(100L, Scalar(reopened, "SELECT n FROM acc WHERE id = 1"));
    }

    [Fact]
    public void AnUnterminatedCommitLogBesideTheUndoJournal_StillUndoesTheRows()
    {
        using (var connection = Open(DirectoryPath))
        {
            Seed(connection);
        }

        // A kill inside the commit log's end marker: the write set exists but the transaction never passed its commit
        // point, so the journal below must still undo the row.
        string journalPath = Path.Combine(DirectoryPath, PersistenceConstants.BatchUndoFileName);
        string commitLogPath = Path.Combine(DirectoryPath, PersistenceConstants.BatchCommitFileName);
        long rowOffset = FirstRecordOffset(Path.Combine(DirectoryPath, "acc.dat"));
        File.WriteAllText(journalPath, $"SCDB-BATCH-UNDO-1\nacc.dat|{rowOffset}\n");
        NewStorage().WriteCommitLog(commitLogPath);
        using (var commitLog = new FileStream(commitLogPath, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            commitLog.SetLength(commitLog.Length - 5);
        }

        using var reopened = Open(DirectoryPath);

        Assert.Equal(0L, Scalar(reopened, "SELECT COUNT(*) FROM acc"));
        Assert.False(File.Exists(journalPath));
        Assert.False(File.Exists(commitLogPath));
    }
}
