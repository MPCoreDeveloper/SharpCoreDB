// <copyright file="NotificationBusTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using SharpCoreDB.Server.Core;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Issue #915, the bus: one per hosted database — a session subscribes to channels, a publish reaches every
/// subscriber of that channel and no one else, and a handle that is disposed (the connection ended) receives nothing.
/// </summary>
public sealed class NotificationBusTests
{
    [Fact]
    public void Publish_ReachesEverySubscriberOfTheChannelAndNoOther()
    {
        var bus = new NotificationBus();
        using var alice = bus.Attach("alice");
        using var bob = bus.Attach("bob");
        using var carol = bus.Attach("carol");
        alice.Listen("jobs");
        bob.Listen("jobs");
        carol.Listen("other");

        Assert.Equal(2, bus.Publish(7, "jobs", "x"));

        Assert.Equal(new WireNotification(7, "jobs", "x"), Assert.Single(ReadAll(alice)));
        Assert.Equal(new WireNotification(7, "jobs", "x"), Assert.Single(ReadAll(bob)));
        Assert.Empty(ReadAll(carol));
    }

    [Fact]
    public void Unlisten_EndsOnlyThatSubscription()
    {
        var bus = new NotificationBus();
        using var alice = bus.Attach("alice");
        alice.Listen("jobs");
        alice.Listen("other");

        alice.Unlisten("jobs");

        Assert.Equal(0, bus.Publish(1, "jobs", "x"));
        Assert.Equal(1, bus.Publish(1, "other", "y"));
        Assert.Equal(new WireNotification(1, "other", "y"), Assert.Single(ReadAll(alice)));
    }

    [Fact]
    public void UnlistenAll_EndsEverySubscription()
    {
        var bus = new NotificationBus();
        using var alice = bus.Attach("alice");
        alice.Listen("jobs");
        alice.Listen("other");

        alice.UnlistenAll();

        Assert.Equal(0, bus.Publish(1, "jobs", "x"));
        Assert.Equal(0, bus.Publish(1, "other", "y"));
        Assert.Empty(ReadAll(alice));
    }

    [Fact]
    public void Listen_TwiceOnTheSameChannel_DeliversOnce()
    {
        var bus = new NotificationBus();
        using var alice = bus.Attach("alice");
        alice.Listen("jobs");
        alice.Listen("jobs");

        Assert.Equal(1, bus.Publish(1, "jobs", "x"));
        Assert.Single(ReadAll(alice));
    }

    [Fact]
    public void Dispose_RemovesTheSessionSoPublishingReachesNobody()
    {
        var bus = new NotificationBus();
        var alice = bus.Attach("alice");
        alice.Listen("jobs");

        alice.Dispose();

        Assert.Equal(0, bus.Publish(1, "jobs", "x"));
        Assert.True(alice.Reader.Completion.IsCompleted);
    }

    [Fact]
    public void TwoDatabases_HaveTheirOwnBuses()
    {
        var testdb = new NotificationBus();
        var master = new NotificationBus();
        using var alice = testdb.Attach("alice");
        using var bob = master.Attach("bob");
        alice.Listen("jobs");
        bob.Listen("jobs");

        Assert.Equal(1, testdb.Publish(1, "jobs", "here"));
        Assert.Single(ReadAll(alice));
        Assert.Empty(ReadAll(bob));

        Assert.Equal(1, master.Publish(2, "jobs", "elsewhere"));
        Assert.Single(ReadAll(bob));
        Assert.Empty(ReadAll(alice));
    }

    private static List<WireNotification> ReadAll(SessionNotifications handle)
    {
        var notifications = new List<WireNotification>();
        while (handle.Reader.TryRead(out var notification))
        {
            notifications.Add(notification);
        }

        return notifications;
    }
}
