// <copyright file="SqlTransactionStatement.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;

/// <summary>
/// Executes the standard SQL transaction statements on a database: <c>BEGIN</c> / <c>BEGIN TRANSACTION</c>,
/// <c>START TRANSACTION</c>, <c>COMMIT [WORK|TRANSACTION]</c>, <c>ROLLBACK [WORK|TRANSACTION]</c> and
/// <c>SET TRANSACTION …</c>, wired to the transaction engine both storage layouts already own
/// (<see cref="IDatabase.BeginBatchUpdate"/>, <see cref="IDatabase.EndBatchUpdate"/>,
/// <see cref="IDatabase.CancelBatchUpdate"/>). One reader for both layouts, so the same statement starts, commits and
/// rolls back the same way on directory and single-file storage.
/// <para>
/// <c>SET TRANSACTION ISOLATION LEVEL …</c> is validated and accepted: the engine runs one write transaction at a time
/// behind a single write lock, which is at least as strong as every level the standard names, so a request for a weaker
/// level is satisfied by the stronger guarantee the engine already gives.
/// </para>
/// <para>
/// <c>SAVEPOINT</c>, <c>RELEASE SAVEPOINT</c> and <c>ROLLBACK TO SAVEPOINT</c> run <em>inside</em> an active
/// transaction through <see cref="SqlSavepointManager"/>: a savepoint is a logical snapshot of every table's rows
/// (neither storage engine has nested transactions or an undo log), so rolling back to it restores the rows as they
/// were when it was defined. The snapshot is discarded by commit, rollback or release.
/// </para>
/// </summary>
internal static class SqlTransactionStatement
{
    /// <summary>
    /// The first words a transaction statement can start with. Checked on a span before anything is tokenized, so an
    /// ordinary INSERT/SELECT/UPDATE/DELETE statement pays one span comparison and allocates nothing — the batch
    /// allocation canary (<c>WholeFileSnapshotTests</c>) fails a per-statement token list.
    /// </summary>
    private static readonly string[] LeadingKeywords =
        ["BEGIN", "START", "COMMIT", "ROLLBACK", SavepointKeyword, "RELEASE", "SET"];

    private const string SavepointKeyword = "SAVEPOINT";
    private const string TransactionKeyword = "TRANSACTION";

    /// <summary>T-SQL's abbreviation of <c>TRANSACTION</c> — <c>BEGIN TRAN</c>, <c>COMMIT TRAN</c>, <c>ROLLBACK TRAN</c> (issue #942).</summary>
    private const string TransactionAbbreviation = "TRAN";

    /// <summary>Whether <paramref name="token"/> is the optional transaction word, spelled out or abbreviated.</summary>
    private static bool IsTransactionWord(string token) => token is TransactionKeyword or TransactionAbbreviation;

    private enum Command
    {
        None,
        Begin,
        Commit,
        Rollback,
        Savepoint,
        ReleaseSavepoint,
        RollbackToSavepoint,
        SetTransaction,
    }

    /// <summary>
    /// Executes <paramref name="sql"/> when it is a transaction statement.
    /// </summary>
    /// <param name="sql">The SQL statement.</param>
    /// <param name="database">The database whose transaction engine the statement drives.</param>
    /// <returns><see langword="true"/> when the statement was a transaction statement and has been executed.</returns>
    internal static bool TryExecute(string sql, IDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);

        if (!StartsWithTransactionKeyword(sql) || !TryReadCommand(sql, out var command, out var savepointName))
        {
            return false;
        }

        switch (command)
        {
            case Command.Begin:
                database.BeginBatchUpdate();
                SqlSavepointManager.Reset(database);
                return true;

            case Command.Commit:
                database.EndBatchUpdate();
                SqlSavepointManager.Reset(database);
                return true;

            case Command.Rollback:
                database.CancelBatchUpdate();
                SqlSavepointManager.Reset(database);
                return true;

            case Command.SetTransaction:
                // Validated in TryReadCommand; the engine's single write transaction already gives the strongest
                // isolation level, so there is nothing to reconfigure.
                return true;

            case Command.Savepoint:
                SqlSavepointManager.Savepoint(database, savepointName);
                return true;

            case Command.ReleaseSavepoint:
                SqlSavepointManager.Release(database, savepointName);
                return true;

            case Command.RollbackToSavepoint:
                SqlSavepointManager.RollbackTo(database, savepointName);
                return true;

            default:
                return false;
        }
    }

    /// <summary>Which plain transaction statement a piece of SQL is, for a host that runs the transaction itself.</summary>
    internal enum TransactionStatementKind
    {
        None,
        Begin,
        Commit,
        Rollback,
    }

    /// <summary>
    /// Classifies <paramref name="sql"/> as a plain <c>BEGIN</c> / <c>COMMIT</c> / <c>ROLLBACK</c> or not. The ADO.NET
    /// and EF Core connections use it to open a multi-writer transaction on the connection's own MVCC handle (issue
    /// #927) instead of delegating to <see cref="TryExecute"/>, which drives the single-writer batch update.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <returns>The kind.</returns>
    internal static TransactionStatementKind Classify(string sql)
    {
        if (!StartsWithTransactionKeyword(sql) || !TryReadCommand(sql, out var command, out _))
        {
            return TransactionStatementKind.None;
        }

        return command switch
        {
            Command.Begin => TransactionStatementKind.Begin,
            Command.Commit => TransactionStatementKind.Commit,
            Command.Rollback => TransactionStatementKind.Rollback,
            _ => TransactionStatementKind.None,
        };
    }

    private static bool StartsWithTransactionKeyword(string sql)
    {
        var span = sql.AsSpan().TrimStart();
        foreach (var keyword in LeadingKeywords)
        {
            if (!span.StartsWith(keyword, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // The word must end here: `BEGINNING` is not `BEGIN`.
            if (span.Length == keyword.Length)
            {
                return true;
            }

            char next = span[keyword.Length];
            if (!char.IsLetterOrDigit(next) && next != '_')
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryReadCommand(string sql, out Command command, out string savepointName)
    {
        command = Command.None;
        savepointName = string.Empty;

        var tokens = SqlStatementTokenizer.Tokenize(sql, splitOnCommas: true);
        if (tokens.Count == 0)
        {
            return false;
        }

        switch (Upper(tokens, 0))
        {
            case "BEGIN":
                return TryReadBegin(tokens, ref command);

            case "START":
                if (!IsTransactionWord(Upper(tokens, 1)) || !TryValidateModes(tokens, 2))
                {
                    return false;
                }

                command = Command.Begin;
                return true;

            case "COMMIT":
                if (!IsOptionalTail(tokens, 1))
                {
                    return false;
                }

                command = Command.Commit;
                return true;

            case "ROLLBACK":
                return TryReadRollback(tokens, out command, out savepointName);

            case SavepointKeyword:
                if (tokens.Count != 2)
                {
                    return false;
                }

                savepointName = Unquote(tokens[1]);
                command = Command.Savepoint;
                return true;

            case "RELEASE":
                return TryReadRelease(tokens, out command, out savepointName);

            case "SET":
                if (Upper(tokens, 1) != TransactionKeyword || tokens.Count < 3 || !TryValidateModes(tokens, 2))
                {
                    return false;
                }

                command = Command.SetTransaction;
                return true;

            default:
                return false;
        }
    }

    private static bool TryReadBegin(List<string> tokens, ref Command command)
    {
        int index = 1;
        if (Upper(tokens, index) is "DEFERRED" or "IMMEDIATE" or "EXCLUSIVE")
        {
            index++;
        }

        if (IsTransactionWord(Upper(tokens, index)))
        {
            index++;
        }

        if (index != tokens.Count)
        {
            return false;
        }

        command = Command.Begin;
        return true;
    }

    private static bool TryReadRollback(List<string> tokens, out Command command, out string savepointName)
    {
        command = Command.None;
        savepointName = string.Empty;

        if (Upper(tokens, 1) == "TO")
        {
            int index = Upper(tokens, 2) == SavepointKeyword ? 3 : 2;
            if (tokens.Count != index + 1)
            {
                return false;
            }

            savepointName = Unquote(tokens[index]);
            command = Command.RollbackToSavepoint;
            return true;
        }

        if (!IsOptionalTail(tokens, 1))
        {
            return false;
        }

        command = Command.Rollback;
        return true;
    }

    private static bool TryReadRelease(List<string> tokens, out Command command, out string savepointName)
    {
        command = Command.None;
        savepointName = string.Empty;

        int index = Upper(tokens, 1) == SavepointKeyword ? 2 : 1;
        if (tokens.Count != index + 1)
        {
            return false;
        }

        savepointName = Unquote(tokens[index]);
        command = Command.ReleaseSavepoint;
        return true;
    }

    /// <summary>Whether everything after the command keyword is an optional <c>TRANSACTION</c> or <c>WORK</c>.</summary>
    private static bool IsOptionalTail(List<string> tokens, int index)
    {
        if (tokens.Count == index)
        {
            return true;
        }

        return tokens.Count == index + 1 && (IsTransactionWord(Upper(tokens, index)) || Upper(tokens, index) == "WORK");
    }

    /// <summary>
    /// Validates a comma-separated transaction mode list (<c>ISOLATION LEVEL …</c>, <c>READ ONLY|WRITE</c>,
    /// <c>[NOT] DEFERRABLE</c>). An empty list is valid — it means "all defaults".
    /// </summary>
    private static bool TryValidateModes(List<string> tokens, int start)
    {
        int index = start;
        while (index < tokens.Count)
        {
            var word = Upper(tokens, index);
            if (word == "ISOLATION" && Upper(tokens, index + 1) == "LEVEL")
            {
                index += 2;
                if (!TrySkipIsolationLevel(tokens, ref index))
                {
                    return false;
                }
            }
            else if (word == "READ" && Upper(tokens, index + 1) is "ONLY" or "WRITE")
            {
                index += 2;
            }
            else if (word == "DEFERRABLE")
            {
                index++;
            }
            else if (word == "NOT" && Upper(tokens, index + 1) == "DEFERRABLE")
            {
                index += 2;
            }
            else
            {
                return false;
            }
        }

        return true;
    }

    private static bool TrySkipIsolationLevel(List<string> tokens, ref int index)
    {
        var first = Upper(tokens, index);
        switch (first)
        {
            case "READ" when Upper(tokens, index + 1) is "UNCOMMITTED" or "COMMITTED":
                index += 2;
                return true;

            case "REPEATABLE" when Upper(tokens, index + 1) == "READ":
                index += 2;
                return true;

            case "SERIALIZABLE":
                index++;
                return true;

            default:
                return false;
        }
    }

    private static string Upper(List<string> tokens, int index) =>
        index < tokens.Count ? tokens[index].ToUpperInvariant() : string.Empty;

    private static string Unquote(string token)
    {
        if (token.Length < 2)
        {
            return token;
        }

        return token[0] switch
        {
            '"' when token[^1] == '"' => token[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal),
            '`' when token[^1] == '`' => token[1..^1],
            '[' when token[^1] == ']' => token[1..^1],
            '\'' when token[^1] == '\'' => token[1..^1],
            _ => token,
        };
    }
}
