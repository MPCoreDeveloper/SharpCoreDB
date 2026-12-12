// <copyright file="DirectorySwapRetryTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Storage;

using System;
using System.Collections.Generic;
using System.IO;
using Xunit;

/// <summary>
/// Unit-level contract of the retry that <c>DatabaseFactory.ChangePassword</c> uses for the directory swap
/// (<see cref="DatabaseFactory.MoveWithRetry"/>), added with the issue #663 fix.
/// <para>
/// Why this is a unit test and not an engine test: the reason to retry is a <em>transient</em> Windows refusal — a
/// freshly written directory held for a moment by a scanner or the indexer — which no test can schedule. The
/// filesystem path itself is covered end-to-end by <see cref="DirectoryDisposeReleaseTests"/>; here the call to
/// <c>Directory.Move</c> is replaced by a delegate, so the interesting part is pinned exactly: how many attempts run,
/// how long the pauses are, that only IO refusals are retried, and what a persistent refusal finally reports.
/// </para>
/// </summary>
public sealed class DirectorySwapRetryTests
{
    [Fact]
    public void MoveWithRetry_FirstAttemptSucceeds_MovesOnceAndDoesNotPause()
    {
        var moves = new List<string>();
        var pauses = new List<int>();

        DatabaseFactory.MoveWithRetry(
            (source, target) => moves.Add($"{source}->{target}"),
            "from",
            "to",
            DatabaseFactory.DirectorySwapAttempts,
            pauses.Add);

        Assert.Equal(["from->to"], moves);
        Assert.Empty(pauses);
    }

    [Fact]
    public void MoveWithRetry_TransientRefusal_ClearsOnALaterAttempt()
    {
        int attempts = 0;
        var pauses = new List<int>();

        // Two refusals, then the scanner lets go — the case the retry exists for.
        DatabaseFactory.MoveWithRetry(
            (_, _) =>
            {
                if (++attempts < 3)
                {
                    throw new IOException("Access to the path 'to' is denied.");
                }
            },
            "from",
            "to",
            DatabaseFactory.DirectorySwapAttempts,
            pauses.Add);

        Assert.Equal(3, attempts);
        Assert.Equal([25, 50], pauses);
    }

    [Fact]
    public void MoveWithRetry_PersistentRefusal_ReportsEveryDetailAfterTheLastAttempt()
    {
        int attempts = 0;
        var pauses = new List<int>();
        var refusal = new UnauthorizedAccessException("Access to the path 'C:\\db' is denied.");

        var failure = Assert.Throws<IOException>(() => DatabaseFactory.MoveWithRetry(
            (_, _) =>
            {
                attempts++;
                throw refusal;
            },
            "C:\\db",
            "C:\\db.bak",
            DatabaseFactory.DirectorySwapAttempts,
            pauses.Add));

        // Every attempt was made, and the pause grew between them but was not taken after the last one.
        Assert.Equal(DatabaseFactory.DirectorySwapAttempts, attempts);
        Assert.Equal([25, 50, 75], pauses);

        // The message has to name the culprit and the remedy: a bare "access denied" is what the issue complained about.
        Assert.Contains("C:\\db", failure.Message, StringComparison.Ordinal);
        Assert.Contains("still open", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Close every open database handle", failure.Message, StringComparison.Ordinal);

        // The original Windows failure is kept so a caller logging it still sees the share violation.
        Assert.Same(refusal, failure.InnerException);
    }

    [Fact]
    public void MoveWithRetry_NonIoFailure_IsSurfacedImmediately()
    {
        int attempts = 0;
        var pauses = new List<int>();

        // A programming error is not a transient lock: retrying it four times would only hide it.
        Assert.Throws<InvalidOperationException>(() => DatabaseFactory.MoveWithRetry(
            (_, _) =>
            {
                attempts++;
                throw new InvalidOperationException("boom");
            },
            "from",
            "to",
            DatabaseFactory.DirectorySwapAttempts,
            pauses.Add));

        Assert.Equal(1, attempts);
        Assert.Empty(pauses);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void MoveWithRetry_NoAttempts_IsRejected(int attempts)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => DatabaseFactory.MoveWithRetry(
            (_, _) => { },
            "from",
            "to",
            attempts,
            _ => { }));
    }
}
