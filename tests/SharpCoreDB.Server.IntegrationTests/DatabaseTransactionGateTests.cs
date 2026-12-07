// <copyright file="DatabaseTransactionGateTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using SharpCoreDB.Server.Core;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Direct unit tests for <see cref="DatabaseTransactionGate"/> (issue #564). These are fast and engine-free, and
/// they exist so the gate's owner/acquire/release/enter semantics are pinned — both for correctness and as the
/// test host of the <c>server-transactions</c> mutation slice.
/// </summary>
public sealed class DatabaseTransactionGateTests
{
    private static readonly TimeSpan ShortWait = TimeSpan.FromMilliseconds(150);

    [Fact]
    public void NewGate_HasNoOwner()
    {
        var gate = new DatabaseTransactionGate();

        Assert.Null(gate.Owner);
        Assert.False(gate.IsOwner("s1"));
    }

    [Fact]
    public async Task AcquireOwnership_WithNullOrEmptySession_Throws()
    {
        var gate = new DatabaseTransactionGate();

        await Assert.ThrowsAsync<ArgumentNullException>(
            () => gate.AcquireOwnershipAsync(null!, ShortWait, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => gate.AcquireOwnershipAsync(string.Empty, ShortWait, CancellationToken.None));
    }

    [Fact]
    public async Task AcquireOwnership_SetsOwnerCaseSensitively()
    {
        var gate = new DatabaseTransactionGate();

        Assert.True(await gate.AcquireOwnershipAsync("s1", ShortWait, CancellationToken.None));

        Assert.Equal("s1", gate.Owner);
        Assert.True(gate.IsOwner("s1"));
        Assert.False(gate.IsOwner("S1"));
        Assert.False(gate.IsOwner("s2"));
    }

    [Fact]
    public async Task AcquireOwnership_WhileHeld_TimesOutAndKeepsTheOwner()
    {
        var gate = new DatabaseTransactionGate();
        Assert.True(await gate.AcquireOwnershipAsync("s1", ShortWait, CancellationToken.None));

        Assert.False(await gate.AcquireOwnershipAsync("s2", ShortWait, CancellationToken.None));
        Assert.Equal("s1", gate.Owner);
    }

    [Fact]
    public async Task ReleaseOwnership_ByNonOwner_IsNoOp()
    {
        var gate = new DatabaseTransactionGate();
        Assert.True(await gate.AcquireOwnershipAsync("s1", ShortWait, CancellationToken.None));

        gate.ReleaseOwnership("s2");

        Assert.Equal("s1", gate.Owner);
        Assert.True(gate.IsOwner("s1"));
    }

    [Fact]
    public async Task ReleaseOwnership_ByOwner_FreesTheGateForTheNextOwner()
    {
        var gate = new DatabaseTransactionGate();
        Assert.True(await gate.AcquireOwnershipAsync("s1", ShortWait, CancellationToken.None));

        gate.ReleaseOwnership("s1");

        Assert.Null(gate.Owner);
        Assert.False(gate.IsOwner("s1"));
        Assert.True(await gate.AcquireOwnershipAsync("s2", ShortWait, CancellationToken.None));
        Assert.Equal("s2", gate.Owner);
    }

    [Fact]
    public async Task Enter_WhenFree_Succeeds_AndExitReleases()
    {
        var gate = new DatabaseTransactionGate();

        Assert.True(await gate.EnterAsync(ShortWait, CancellationToken.None));
        gate.Exit();

        // If Exit did not release the semaphore, this second enter would block and time out.
        Assert.True(await gate.EnterAsync(ShortWait, CancellationToken.None));
        gate.Exit();
    }

    [Fact]
    public async Task Enter_WhileAnOwnerHolds_TimesOut()
    {
        var gate = new DatabaseTransactionGate();
        Assert.True(await gate.AcquireOwnershipAsync("s1", ShortWait, CancellationToken.None));

        Assert.False(await gate.EnterAsync(ShortWait, CancellationToken.None));

        gate.ReleaseOwnership("s1");
        Assert.True(await gate.EnterAsync(ShortWait, CancellationToken.None));
        gate.Exit();
    }
}
