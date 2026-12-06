// <copyright file="ManagementActivityRegistry.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Server.Core.Observability;

using System;
using System.Collections.Generic;
using System.Diagnostics;

/// <summary>One query that is running right now (issue #573).</summary>
/// <param name="SessionId">The session that issued it.</param>
/// <param name="Database">The database it runs against.</param>
/// <param name="User">The authenticated user, when the session has one.</param>
/// <param name="SqlPreview">A bounded preview of the statement (never the whole text).</param>
/// <param name="StartedUtc">When it started.</param>
/// <param name="ElapsedMs">How long it has been running, measured at snapshot time.</param>
public sealed record ActiveQueryEntry(
    string SessionId,
    string Database,
    string User,
    string SqlPreview,
    DateTimeOffset StartedUtc,
    double ElapsedMs);

/// <summary>
/// A session that asked to <c>BeginTransaction</c> while another one already holds the database's storage
/// transaction. That is the only "lock wait" this engine has: one storage transaction per database (#560), so the
/// second caller is refused rather than queued — the refusal is what a monitor has to show.
/// </summary>
/// <param name="SessionId">The session that was refused.</param>
/// <param name="Database">The database it asked for.</param>
/// <param name="User">The authenticated user, when the session has one.</param>
/// <param name="BlockedBySession">The session that holds the transaction, when it is known.</param>
/// <param name="AtUtc">When the refusal happened.</param>
public sealed record TransactionConflict(
    string SessionId,
    string Database,
    string User,
    string BlockedBySession,
    DateTimeOffset AtUtc);

/// <summary>The activity snapshot an Operate view renders (issue #573).</summary>
/// <param name="Timestamp">When the snapshot was taken.</param>
/// <param name="ActiveSessionCount">Sessions the <c>SessionManager</c> currently holds.</param>
/// <param name="ActiveQueries">The queries executing right now, oldest first.</param>
/// <param name="TransactionConflicts">The most recent refusals, oldest first (bounded).</param>
public sealed record ManagementActivity(
    DateTimeOffset Timestamp,
    int ActiveSessionCount,
    IReadOnlyList<ActiveQueryEntry> ActiveQueries,
    IReadOnlyList<TransactionConflict> TransactionConflicts);

/// <summary>
/// A bounded, process-wide record of what the server is executing right now (issue #573: the server exposed health
/// and Prometheus counters only — no active queries, no blocked sessions, no lock waits).
/// <para>
/// Deliberately in memory and lossy: a monitor must not grow without bound, so an in-flight entry is removed by the
/// scope that created it and the conflict queue keeps the last <see cref="MaxConflicts"/>. Nothing here is durable —
/// that is the audit stream's job (#576).
/// </para>
/// <para>
/// Truthfulness rules: an entry exists only while a call is genuinely executing (the scope is disposed in a
/// <c>finally</c>), the SQL preview is truncated to <see cref="PreviewLength"/> characters, and the only "wait" this
/// engine can produce is a transaction conflict — reported as one, never as a generic "lock wait".
/// </para>
/// </summary>
public static class ManagementActivityRegistry
{
    /// <summary>How many characters of a statement a snapshot carries.</summary>
    public const int PreviewLength = 160;

    /// <summary>How many active entries are kept (a flood drops the newest rather than growing).</summary>
    public const int MaxActiveQueries = 256;

    /// <summary>How many transaction conflicts are kept.</summary>
    public const int MaxConflicts = 50;

    private static readonly Lock Gate = new();
    private static readonly Dictionary<long, InFlight> Running = [];
    private static readonly Queue<TransactionConflict> Conflicts = new();
    private static long _sequence;

    /// <summary>
    /// Marks a query as running until the returned scope is disposed. Always dispose it in a <c>finally</c>.
    /// </summary>
    /// <param name="sessionId">The session issuing the query.</param>
    /// <param name="database">The database it runs against.</param>
    /// <param name="user">The authenticated user, when known.</param>
    /// <param name="sql">The statement (truncated in the entry).</param>
    /// <returns>A scope that removes the entry when disposed.</returns>
    public static IDisposable Begin(string sessionId, string database, string? user, string sql)
    {
        var id = Interlocked.Increment(ref _sequence);
        var entry = new InFlight(
            sessionId ?? string.Empty,
            database ?? string.Empty,
            user ?? string.Empty,
            Preview(sql),
            DateTimeOffset.UtcNow,
            Stopwatch.GetTimestamp());

        lock (Gate)
        {
            if (Running.Count < MaxActiveQueries)
            {
                Running[id] = entry;
            }
        }

        return new Scope(id);
    }

    /// <summary>
    /// Records that a session was refused a transaction because another one holds it.
    /// </summary>
    /// <param name="sessionId">The refused session.</param>
    /// <param name="database">The database it asked for.</param>
    /// <param name="user">The authenticated user, when known.</param>
    /// <param name="blockedBySession">The session holding the transaction, when known.</param>
    public static void RecordTransactionConflict(string sessionId, string database, string? user, string? blockedBySession)
    {
        var conflict = new TransactionConflict(
            sessionId ?? string.Empty,
            database ?? string.Empty,
            user ?? string.Empty,
            blockedBySession ?? string.Empty,
            DateTimeOffset.UtcNow);

        lock (Gate)
        {
            Conflicts.Enqueue(conflict);
            while (Conflicts.Count > MaxConflicts)
            {
                Conflicts.Dequeue();
            }
        }
    }

    /// <summary>
    /// Takes a snapshot of the current activity.
    /// </summary>
    /// <param name="activeSessionCount">The session count the caller read from the <c>SessionManager</c>.</param>
    /// <returns>The snapshot; both lists are copies.</returns>
    public static ManagementActivity Snapshot(int activeSessionCount)
    {
        var timestamp = Stopwatch.GetTimestamp();

        lock (Gate)
        {
            List<ActiveQueryEntry> queries = new(Running.Count);
            foreach (var entry in Running.Values)
            {
                queries.Add(new ActiveQueryEntry(
                    entry.SessionId,
                    entry.Database,
                    entry.User,
                    entry.SqlPreview,
                    entry.StartedUtc,
                    Stopwatch.GetElapsedTime(entry.StartedTimestamp, timestamp).TotalMilliseconds));
            }

            queries.Sort(static (left, right) => left.StartedUtc.CompareTo(right.StartedUtc));
            return new ManagementActivity(DateTimeOffset.UtcNow, activeSessionCount, queries, [.. Conflicts]);
        }
    }

    /// <summary>Clears the registry. Test-only entry point.</summary>
    public static void Reset()
    {
        lock (Gate)
        {
            Running.Clear();
            Conflicts.Clear();
        }
    }

    private static string Preview(string sql)
    {
        var text = (sql ?? string.Empty).Trim().ReplaceLineEndings(" ");
        return text.Length <= PreviewLength ? text : text[..PreviewLength] + "…";
    }

    private sealed record InFlight(
        string SessionId,
        string Database,
        string User,
        string SqlPreview,
        DateTimeOffset StartedUtc,
        long StartedTimestamp);

    private sealed class Scope(long id) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            lock (Gate)
            {
                Running.Remove(id);
            }
        }
    }
}
