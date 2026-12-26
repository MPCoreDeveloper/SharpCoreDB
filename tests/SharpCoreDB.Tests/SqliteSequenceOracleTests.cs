// <copyright file="SqliteSequenceOracleTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Data.Sqlite;
using SharpCoreDB.Data.Provider;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// Issue #983 (outside review of 26 December 2026, §5.2 — spec 017): a seeded generator of statement SEQUENCES on top
/// of the live-SQLite oracle. The generated oracle (<see cref="SqliteGeneratedOracleTests"/>) draws rows and single
/// statements; every open defect of the review (E.10, E.11, E.12, E.14) needs a sequence — a write, a rollback, a
/// reopen. This class draws a base table and then a random sequence of DML, transactions (BEGIN / COMMIT / ROLLBACK),
/// DDL and a REOPEN step, runs it on SQLite and on SharpCoreDB and compares the whole table and one indexed read
/// after every step. A failing sequence is shortened by dropping one step at a time before it is reported, with its
/// seed, so the report is a minimal reproducer.
/// <para>
/// <b>Gate vs hunt.</b> The default run (fixed seeds 1..<see cref="DefaultSeeds"/> + <c>SQLITE_SEQUENCE_SEEDS</c>,
/// single-file layout, DDL allowed, no covering index) is what CI runs and must stay green. <c>SQLITE_SEQUENCE_SCOPE=all</c>
/// widens the same generator to the directory layout and the covering index — the nightly hunt, which is expected to
/// keep finding the open findings of the review (E.12, E.14, E.13) until their issues are fixed.
/// <c>SQLITE_SEQUENCE_SEED_START</c> moves the window (new seeds every night), <c>SQLITE_SEQUENCE_FILTER</c> re-runs
/// one seed alone by name. Both engines answer a refusal as a refusal: when the statement fails on both, the sequence
/// step agrees (error wording is the corpus's business, not the generator's — the review's prototype did the same).
/// </para>
/// </summary>
public sealed class SqliteSequenceOracleTests : IDisposable
{
    private const string Reopen = "REOPEN";

    private const int DefaultSeeds = 8;

    private const int DefaultSteps = 10;

    private static readonly string[] BaseSetup =
    [
        "CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, n INTEGER)",
        "INSERT INTO t VALUES (1, 'x', 1)",
        "INSERT INTO t VALUES (2, 'y', 2)",
        "INSERT INTO t VALUES (3, 'z', 3)",
    ];

    /// <summary>The state checks compared after every step: the whole table, one indexed read, one filtered read.</summary>
    private static readonly string[] Checks =
    [
        "SELECT id, a, n FROM t ORDER BY id",
        "SELECT id FROM t WHERE a = 'x' ORDER BY id",
        "SELECT id FROM t WHERE n = 2 ORDER BY id",
    ];

    private readonly DialectProfileTestHost _host = new("SCDB_SqliteSequenceOracle", "sqlseq");

    public void Dispose() => _host.Dispose();

    [Fact]
    public void GeneratedSequences_MatchLiveSqlite()
    {
        bool wide = string.Equals(
            Environment.GetEnvironmentVariable("SQLITE_SEQUENCE_SCOPE"), "all", StringComparison.OrdinalIgnoreCase);
        int seedStart = ReadInt("SQLITE_SEQUENCE_SEED_START", 1);
        int seedCount = ReadInt("SQLITE_SEQUENCE_SEEDS", wide ? 25 : DefaultSeeds);
        string? filter = Environment.GetEnvironmentVariable("SQLITE_SEQUENCE_FILTER");
        bool[] layouts = wide ? [false, true] : [true];

        var failures = new List<string>();
        int sequences = 0;

        for (int seed = seedStart; seed < seedStart + seedCount; seed++)
        {
            string name = $"seq{seed:D4}";
            if (!string.IsNullOrEmpty(filter) && !name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            sequences++;
            string[] sequence = GenerateSequence(seed, ddl: true, include: wide, steps: DefaultSteps);

            foreach (bool singleFile in layouts)
            {
                string? difference = CheckSequence(sequence, singleFile);
                if (difference is null)
                {
                    continue;
                }

                string[] shortened = Shorten(sequence, singleFile, out string? minimal);
                failures.Add(
                    $"{name} [{(singleFile ? "single-file" : "directory")}]: {minimal ?? difference}{Environment.NewLine}" +
                    $"    seed {seed}: {string.Join("; ", shortened)}");
            }
        }

        Assert.True(sequences > 0, "The sequence oracle produced no sequences (check SQLITE_SEQUENCE_FILTER).");
        Assert.True(
            failures.Count == 0,
            $"{failures.Count} generated sequence(s) disagreed with live SQLite:{Environment.NewLine}" +
            string.Join(Environment.NewLine, failures));
    }

    /// <summary>Runs a sequence on SQLite and on SharpCoreDB and returns the first difference, or null when they agree.</summary>
    /// <param name="sequence">The statements (and <see cref="Reopen"/> steps).</param>
    /// <param name="singleFile">Whether to run the single-file or the directory layout.</param>
    /// <returns>The step that differed with both answers, or <see langword="null"/>.</returns>
    internal string? CheckSequence(string[] sequence, bool singleFile)
    {
        string id = Guid.NewGuid().ToString("N");
        using var session = new SequenceSession(
            Path.Combine(_host.Root, $"seq_{id}.db"),
            Path.Combine(_host.Root, $"seq_{id}{(singleFile ? ".scdb" : "dir")}"));

        foreach (string statement in BaseSetup)
        {
            string? setup = session.Run(statement);
            if (setup is not null)
            {
                return $"base setup '{statement}': {setup}";
            }
        }

        foreach (string statement in sequence)
        {
            if (statement == Reopen)
            {
                session.Reopen();
                continue;
            }

            string? difference = session.Run(statement);
            if (difference is not null)
            {
                return $"'{statement}': {difference}";
            }

            foreach (string check in Checks)
            {
                string? checkDifference = session.Run(check);
                if (checkDifference is not null)
                {
                    return $"after '{statement}', '{check}': {checkDifference}";
                }
            }
        }

        return null;
    }

    /// <summary>Shortens a failing sequence by dropping one statement at a time while it still fails.</summary>
    /// <param name="sequence">The failing sequence.</param>
    /// <param name="singleFile">The layout it failed on.</param>
    /// <param name="difference">The difference of the shortest failing form found.</param>
    /// <returns>The shortest failing sequence found.</returns>
    private string[] Shorten(string[] sequence, bool singleFile, out string? difference)
    {
        difference = CheckSequence(sequence, singleFile);
        for (bool again = true; again;)
        {
            again = false;
            for (int drop = 0; drop < sequence.Length; drop++)
            {
                string[] candidate = [.. sequence.Where((_, index) => index != drop)];
                string? candidateDifference = candidate.Length > 0 ? CheckSequence(candidate, singleFile) : null;
                if (candidateDifference is not null)
                {
                    sequence = candidate;
                    difference = candidateDifference;
                    again = true;
                    break;
                }
            }
        }

        return sequence;
    }

    /// <summary>
    /// Draws one sequence from a seed: an optional index (or a covering index on the wide hunt), then DML, transaction
    /// statements, DDL and a reopen, ending with a reopen so the file on disk is what the last comparison reads.
    /// </summary>
    /// <param name="seed">The seed (the same seed always yields the same sequence).</param>
    /// <param name="ddl">Whether <c>CREATE TABLE</c> is part of the alphabet.</param>
    /// <param name="include">Whether the covering-index statement of #932 is part of the alphabet.</param>
    /// <param name="steps">How many steps the sequence holds.</param>
    /// <returns>The statements in order.</returns>
    internal static string[] GenerateSequence(int seed, bool ddl, bool include, int steps)
    {
        var random = new Lcg((ulong)seed);
        string[] text = ["'x'", "'y'", "'z'"];
        var sequence = new List<string>
        {
            random.Next(3) switch
            {
                0 => "CREATE INDEX ix ON t(a)",
                1 => include ? "CREATE INDEX ix ON t(a) USING BTREE INCLUDE (n)" : "CREATE INDEX ix ON t(n)",
                _ => "SELECT 1",
            },
        };

        bool tx = false;
        int tables = 0;

        for (int i = 0; i < steps; i++)
        {
            int roll = random.Next(ddl ? 9 : 8);
            if (roll == 0)
            {
                sequence.Add(Reopen);
                tx = false;
            }
            else if (roll <= 2)
            {
                sequence.Add(tx
                    ? (random.Next(2) == 0 ? "COMMIT" : "ROLLBACK")
                    : "BEGIN");
                tx = !tx;
            }
            else if (roll == 3)
            {
                sequence.Add($"INSERT INTO t VALUES ({random.Next(1, 7)}, {random.Pick(text)}, {random.Next(5)})");
            }
            else if (roll <= 5)
            {
                sequence.Add(random.Next(2) == 0
                    ? $"UPDATE t SET a = {random.Pick(text)} WHERE id = {random.Next(1, 7)}"
                    : $"UPDATE t SET n = {random.Next(5)} WHERE id = {random.Next(1, 7)}");
            }
            else if (roll == 6)
            {
                sequence.Add($"UPDATE t SET n = n + 1 WHERE a = {random.Pick(text)}");
            }
            else if (roll == 7)
            {
                sequence.Add($"DELETE FROM t WHERE a = {random.Pick(text)}");
            }
            else
            {
                sequence.Add($"CREATE TABLE u{tables++} (id INTEGER PRIMARY KEY)");
            }
        }

        if (tx)
        {
            sequence.Add("COMMIT");
        }

        sequence.Add(Reopen);
        return [.. sequence];
    }

    private static int ReadInt(string variable, int fallback)
    {
        string? raw = Environment.GetEnvironmentVariable(variable);
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed > 0
            ? parsed
            : fallback;
    }

    /// <summary>
    /// One pair of live engines (SQLite and a SharpCoreDB connection) over two fresh databases, with the reopen step
    /// the sequence generator needs. A statement is compared as: both succeed with the same rows, or both refuse.
    /// </summary>
    private sealed class SequenceSession : IDisposable
    {
        private readonly string _sqlitePath;
        private readonly string _databasePath;
        private SqliteConnection _sqlite;
        private SharpCoreDBConnection _database;

        internal SequenceSession(string sqlitePath, string databasePath)
        {
            _sqlitePath = sqlitePath;
            _databasePath = databasePath;
            _sqlite = OpenSqlite(sqlitePath);
            _database = OpenSharpCoreDb(databasePath);
        }

        internal void Reopen()
        {
            _sqlite.Dispose();
            _database.Dispose();
            _sqlite = OpenSqlite(_sqlitePath);
            _database = OpenSharpCoreDb(_databasePath);
        }

        internal string? Run(string sql)
        {
            SqliteOracleHarness.Outcome oracle = RunSqlite(_sqlite, sql);
            SqliteOracleHarness.Outcome actual = RunSharpCoreDb(_database, sql);

            // Both engines refusing the statement is agreement (error wording is the corpus's business, not the
            // generator's — the review's prototype compared "ERR" with "ERR" the same way).
            return SqliteOracleHarness.Compare(oracle, actual, compareError: false);
        }

        public void Dispose()
        {
            _sqlite.Dispose();
            try
            {
                _database.Dispose();
            }
            catch
            {
                // a session torn down after a failure is best effort
            }
        }

        private static SqliteConnection OpenSqlite(string path)
        {
            var connection = new SqliteConnection($"Data Source={path};Pooling=False");
            connection.Open();
            return connection;
        }

        private static SharpCoreDBConnection OpenSharpCoreDb(string path)
        {
            var connection = new SharpCoreDBConnection($"Path={path};Password=pw;");
            connection.Open();
            return connection;
        }

        private static SqliteOracleHarness.Outcome RunSqlite(SqliteConnection connection, string sql)
        {
            try
            {
                using var command = CreateSqliteCommand(connection, sql);
                return Read(command, sql, static exception => SqliteOracleHarness.NormalizeSqliteError(exception));
            }
            catch (Exception exception)
            {
                return new SqliteOracleHarness.Outcome(true, SqliteOracleHarness.NormalizeSqliteError(exception), [], []);
            }
        }

        private static SqliteOracleHarness.Outcome RunSharpCoreDb(SharpCoreDBConnection connection, string sql)
        {
            try
            {
                using var command = connection.CreateCommand();
                command.CommandText = sql;
                return Read(command, sql, static exception => exception.Message.Trim());
            }
            catch (Exception exception)
            {
                return new SqliteOracleHarness.Outcome(true, exception.Message.Trim(), [], []);
            }
        }

        private static SqliteOracleHarness.Outcome Read(System.Data.Common.DbCommand command, string sql, Func<Exception, string> error)
        {
            try
            {
                if (SqliteOracleHarness.IsNonQuery(sql) || IsTransactionStatement(sql))
                {
                    command.ExecuteNonQuery();
                    return new SqliteOracleHarness.Outcome(false, null, [], []);
                }

                using var reader = command.ExecuteReader();
                var columns = new List<string>();
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    columns.Add(reader.GetName(i));
                }

                var rows = new List<string[]>();
                while (reader.Read())
                {
                    var values = new string[reader.FieldCount];
                    for (int i = 0; i < reader.FieldCount; i++)
                    {
                        values[i] = SqliteOracleHarness.FormatValue(reader.IsDBNull(i) ? null : reader.GetValue(i));
                    }

                    rows.Add(values);
                }

                return new SqliteOracleHarness.Outcome(false, null, columns, rows);
            }
            catch (Exception exception)
            {
                return new SqliteOracleHarness.Outcome(true, error(exception), [], []);
            }
        }

        /// <summary>
        /// The transaction statements of the sequence alphabet are not in <see cref="SqliteOracleHarness.IsNonQuery"/>
        /// (the hand-written corpus never ends a case on one): they are executed, never read.
        /// </summary>
        /// <param name="sql">The statement.</param>
        /// <returns><see langword="true"/> for BEGIN / COMMIT / ROLLBACK / SAVEPOINT / RELEASE.</returns>
        private static bool IsTransactionStatement(string sql)
        {
            string trimmed = sql.TrimStart();
            return trimmed.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.StartsWith("COMMIT", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.StartsWith("ROLLBACK", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.StartsWith("SAVEPOINT", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.StartsWith("RELEASE", StringComparison.OrdinalIgnoreCase);
        }

        private static System.Data.Common.DbCommand CreateSqliteCommand(SqliteConnection connection, string sql)
        {
            var command = connection.CreateCommand();
            command.CommandText = sql;
            return command;
        }
    }

    /// <summary>Deterministic 64-bit linear congruential generator — the same seed yields the same sequence on every runtime.</summary>
    private sealed class Lcg
    {
        private ulong _state;

        internal Lcg(ulong seed) => _state = (seed * 6364136223846793005UL) + 1442695040888963407UL;

        internal int Next(int max)
        {
            _state = (_state * 6364136223846793005UL) + 1442695040888963407UL;
            return (int)((_state >> 33) % (ulong)max);
        }

        internal int Next(int minInclusive, int maxExclusive) => minInclusive + Next(maxExclusive - minInclusive);

        internal T Pick<T>(T[] items) => items[Next(items.Length)];
    }
}



