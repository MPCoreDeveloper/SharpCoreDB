// <copyright file="AnsiPhase5Tests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// ANSI SQL Phase 5: transaction statements through SQL — <c>BEGIN</c> / <c>BEGIN TRANSACTION</c> /
/// <c>START TRANSACTION</c>, <c>COMMIT [WORK|TRANSACTION]</c>, <c>ROLLBACK [WORK|TRANSACTION]</c> and
/// <c>SET TRANSACTION ISOLATION LEVEL …</c> — on both storages. Savepoint statements raise a clear
/// <see cref="NotSupportedException"/> (no engine support).
/// </summary>
public sealed class AnsiPhase5Tests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public AnsiPhase5Tests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_AnsiPhase5_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_AnsiPhase5_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private const string CreateTable = "CREATE TABLE t (id INTEGER PRIMARY KEY, v INTEGER)";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Transaction_BeginInsertRollback_DiscardsTheRow(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        try
        {
            db.ExecuteSQL(CreateTable);
            db.ExecuteSQL("BEGIN");
            db.ExecuteSQL("INSERT INTO t VALUES (1, 10)");
            db.ExecuteSQL("ROLLBACK");

            Assert.Equal(["0"], Count(db));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Transaction_BeginInsertCommit_KeepsTheRow(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        try
        {
            db.ExecuteSQL(CreateTable);
            db.ExecuteSQL("BEGIN TRANSACTION");
            db.ExecuteSQL("INSERT INTO t VALUES (1, 10)");
            db.ExecuteSQL("COMMIT WORK");

            Assert.Equal(["1"], Count(db));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Transaction_StartTransactionAndModes_Work(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        try
        {
            db.ExecuteSQL(CreateTable);

            db.ExecuteSQL("START TRANSACTION");
            db.ExecuteSQL("INSERT INTO t VALUES (1, 10)");
            db.ExecuteSQL("ROLLBACK TRANSACTION");
            Assert.Equal(["0"], Count(db));

            db.ExecuteSQL("BEGIN IMMEDIATE TRANSACTION");
            db.ExecuteSQL("SET TRANSACTION ISOLATION LEVEL SERIALIZABLE, READ WRITE");
            db.ExecuteSQL("INSERT INTO t VALUES (2, 20)");
            db.ExecuteSQL("COMMIT");

            Assert.Equal(["1"], Count(db));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Transaction_InvalidSequences_Throw(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        try
        {
            db.ExecuteSQL(CreateTable);

            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("COMMIT"));
            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("ROLLBACK"));

            db.ExecuteSQL("BEGIN");
            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("BEGIN"));
            db.ExecuteSQL("ROLLBACK");

            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("SET TRANSACTION ISOLATION LEVEL BOGUS"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Transaction_SavepointStatements_ReportNoSupport(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        try
        {
            db.ExecuteSQL(CreateTable);
            db.ExecuteSQL("BEGIN");

            var savepoint = Assert.Throws<NotSupportedException>(() => db.ExecuteSQL("SAVEPOINT sp1"));
            Assert.Contains("SAVEPOINT", savepoint.Message, StringComparison.Ordinal);
            Assert.Throws<NotSupportedException>(() => db.ExecuteSQL("RELEASE SAVEPOINT sp1"));
            Assert.Throws<NotSupportedException>(() => db.ExecuteSQL("ROLLBACK TO SAVEPOINT sp1"));

            db.ExecuteSQL("ROLLBACK");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Transaction_CommitAndRollback_PersistAcrossReopen(bool singleFile)
    {
        var path = singleFile ? _scdbPath : _dirPath;
        var db = _factory.Create(path, "pw");
        try
        {
            db.ExecuteSQL(CreateTable);
            db.ExecuteSQL("BEGIN");
            db.ExecuteSQL("INSERT INTO t VALUES (1, 10)");
            db.ExecuteSQL("COMMIT");

            db.ExecuteSQL("BEGIN");
            db.ExecuteSQL("INSERT INTO t VALUES (2, 20)");
            db.ExecuteSQL("ROLLBACK");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        var reopened = _factory.Create(path, "pw");
        try
        {
            var rows = reopened.ExecuteQuery("SELECT id, v FROM t ORDER BY id");
            Assert.Equal(["1|10"], rows.Select(static row => string.Join("|", row.Values.Select(Text))));
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Transaction_RollbackUndoesUpdateAndDelete(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        try
        {
            db.ExecuteSQL(CreateTable);
            db.ExecuteSQL("INSERT INTO t VALUES (1, 10)");
            db.ExecuteSQL("INSERT INTO t VALUES (2, 20)");

            db.ExecuteSQL("BEGIN");
            db.ExecuteSQL("UPDATE t SET v = 99 WHERE id = 1");
            db.ExecuteSQL("DELETE FROM t WHERE id = 2");
            db.ExecuteSQL("ROLLBACK");

            var rows = db.ExecuteQuery("SELECT id, v FROM t ORDER BY id");
            Assert.Equal(["1|10", "2|20"], rows.Select(static row => string.Join("|", row.Values.Select(Text))));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static string[] Count(IDatabase db) =>
        [.. db.ExecuteQuery("SELECT COUNT(*) AS c FROM t").Select(static row => Text(row.Values.First()))];

    private static string Text(object? value) =>
        value is null or DBNull ? "NULL" : Convert.ToString(value, CultureInfo.InvariantCulture)!;
}
