// <copyright file="OutboxPolicyConsistencyTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.CQRS.Tests;

using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// Regression tests for issue #1202: both outbox stores validate retry policy consistently.
/// </summary>
public sealed class OutboxPolicyConsistencyTests
{
    [Fact]
    public void InMemoryOutboxStore_WithZeroBaseDelay_ThrowsLikePersistentStore()
    {
        var policy = new OutboxRetryPolicyOptions
        {
            BaseDelay = TimeSpan.Zero,
            MaxDelay = TimeSpan.Zero,
            MaxAttempts = 3,
        };

        Assert.Throws<ArgumentException>(() => new InMemoryOutboxStore(policy));
    }

    [Fact]
    public async Task SharpCoreDbOutboxStore_WithSamePolicy_ThrowsArgumentException()
    {
        var policy = new OutboxRetryPolicyOptions
        {
            BaseDelay = TimeSpan.Zero,
            MaxDelay = TimeSpan.Zero,
            MaxAttempts = 3,
        };
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<DatabaseFactory>();
        var path = Path.Combine(Path.GetTempPath(), $"outbox-policy-{Guid.NewGuid():N}.scdb");
        await using var db = factory.Create(path, "pw");

        try
        {
            Assert.Throws<ArgumentException>(() => new SharpCoreDbOutboxStore(db, "outbox", policy));
        }
        finally
        {
            TempFiles.TryDelete(path);
        }
    }

    private static class TempFiles
    {
        public static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (IOException)
            {
                // best-effort cleanup
            }
        }
    }
}
