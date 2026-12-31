// <copyright file="InMemoryEventStoreValidationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.EventSourcing.Tests;

using Xunit;

/// <summary>
/// Regression tests for issue #1203: InMemoryEventStore validates null entries and invalid read ranges.
/// </summary>
public sealed class InMemoryEventStoreValidationTests
{
    [Fact]
    public async Task AppendEventsAsync_WithNullEntries_ThrowsArgumentNullException()
    {
        var store = new InMemoryEventStore();

        await Assert.ThrowsAsync<ArgumentNullException>(
            () => store.AppendEventsAsync(new EventStreamId("a"), null!));
    }

    [Fact]
    public async Task ReadAllAsync_WithInvalidRangeOrLimit_ThrowsArgumentOutOfRangeException()
    {
        var store = new InMemoryEventStore();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.ReadAllAsync(-1, 10));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.ReadAllAsync(1, 0));
    }
}
