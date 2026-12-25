// <copyright file="NotificationBus.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Threading.Channels;

namespace SharpCoreDB.Server.Core;

/// <summary>One NOTIFY delivery: the notifying backend's process id, the channel and the payload (issue #915).</summary>
/// <param name="ProcessId">The <c>pid</c> of the session that notified (the backend key data value).</param>
/// <param name="Channel">The channel notified.</param>
/// <param name="Payload">The payload, empty when none was given.</param>
internal sealed record WireNotification(int ProcessId, string Channel, string Payload);

/// <summary>
/// The LISTEN/NOTIFY bus of one hosted database (issue #915). A session subscribes to channels with
/// <c>LISTEN channel</c>; a <c>NOTIFY</c> (or <c>pg_notify</c>) — at its transaction's commit, or at once outside a
/// transaction — enqueues a <see cref="WireNotification"/> on every session of this database subscribed to that
/// channel, and the connection's pump writes it as a <c>NotificationResponse</c> when the connection is idle.
/// <para>
/// Same server, same database only: the bus hangs off the <see cref="DatabaseInstance"/> beside its advisory locks, so
/// a session on another hosted database never receives these notifications, and nothing crosses processes.
/// </para>
/// </summary>
internal sealed class NotificationBus
{
    private readonly Lock _sync = new();
    private readonly Dictionary<string, HashSet<string>> _channels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SessionNotifications> _sessions = new(StringComparer.Ordinal);

    /// <summary>Registers a connection's notification queue with the bus.</summary>
    /// <param name="sessionId">The connection's session.</param>
    /// <returns>The handle the connection listens, unlistens and reads through; dispose it when the connection ends.</returns>
    public SessionNotifications Attach(string sessionId)
    {
        var handle = new SessionNotifications(this, sessionId);
        lock (_sync)
        {
            _sessions[sessionId] = handle;
        }

        return handle;
    }

    /// <summary>Subscribes a session to a channel (<c>LISTEN channel</c>).</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="channel">The channel, already normalised (unquoted identifiers folded to lower case).</param>
    public void Listen(string sessionId, string channel)
    {
        lock (_sync)
        {
            if (!_sessions.ContainsKey(sessionId))
            {
                return;
            }

            if (!_channels.TryGetValue(channel, out var subscribers))
            {
                subscribers = new HashSet<string>(StringComparer.Ordinal);
                _channels[channel] = subscribers;
            }

            subscribers.Add(sessionId);
        }
    }

    /// <summary>Removes a session's subscription to one channel (<c>UNLISTEN channel</c>).</summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="channel">The channel.</param>
    public void Unlisten(string sessionId, string channel)
    {
        lock (_sync)
        {
            if (_channels.TryGetValue(channel, out var subscribers) && subscribers.Remove(sessionId) && subscribers.Count == 0)
            {
                _channels.Remove(channel);
            }
        }
    }

    /// <summary>Removes all of a session's subscriptions (<c>UNLISTEN *</c>).</summary>
    /// <param name="sessionId">The session.</param>
    public void UnlistenAll(string sessionId)
    {
        lock (_sync)
        {
            List<string>? emptied = null;
            foreach (var (channel, subscribers) in _channels)
            {
                if (subscribers.Remove(sessionId))
                {
                    (emptied ??= []).Add(channel);
                }
            }

            if (emptied is not null)
            {
                foreach (var channel in emptied)
                {
                    _channels.Remove(channel);
                }
            }
        }
    }

    /// <summary>
    /// Delivers one NOTIFY to every session of this database subscribed to the channel. The delivery is queued on each
    /// subscriber's connection; the connection's pump writes it when the connection is idle.
    /// </summary>
    /// <param name="processId">The notifying session's pid (the backend key data value).</param>
    /// <param name="channel">The channel.</param>
    /// <param name="payload">The payload, empty when none was given.</param>
    /// <returns>How many sessions the notification was queued on.</returns>
    public int Publish(int processId, string channel, string payload)
    {
        List<SessionNotifications> targets = [];
        lock (_sync)
        {
            if (_channels.TryGetValue(channel, out var subscribers))
            {
                foreach (var sessionId in subscribers)
                {
                    if (_sessions.TryGetValue(sessionId, out var handle))
                    {
                        targets.Add(handle);
                    }
                }
            }
        }

        foreach (var target in targets)
        {
            target.Enqueue(new WireNotification(processId, channel, payload));
        }

        return targets.Count;
    }

    /// <summary>Drops a session's registrations when it ends (disconnect, expiry, any other removal path).</summary>
    /// <param name="sessionId">The session that ended.</param>
    public void RemoveSession(string sessionId)
    {
        lock (_sync)
        {
            _sessions.Remove(sessionId);
        }

        UnlistenAll(sessionId);
    }
}

/// <summary>
/// One connection's handle to the database's <see cref="NotificationBus"/> (issue #915): the subscription calls
/// (<c>LISTEN</c>, <c>UNLISTEN</c>) and the queue the connection's notification pump reads and writes to the wire.
/// </summary>
internal sealed class SessionNotifications : IDisposable
{
    private readonly NotificationBus _bus;
    private readonly string _sessionId;
    private readonly Channel<WireNotification> _queue = Channel.CreateUnbounded<WireNotification>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    internal SessionNotifications(NotificationBus bus, string sessionId)
    {
        _bus = bus;
        _sessionId = sessionId;
    }

    /// <summary>Gets the queue of notifications waiting to be written to the connection.</summary>
    public ChannelReader<WireNotification> Reader => _queue.Reader;

    /// <summary>Subscribes this session to a channel.</summary>
    /// <param name="channel">The channel.</param>
    public void Listen(string channel) => _bus.Listen(_sessionId, channel);

    /// <summary>Removes this session's subscription to one channel.</summary>
    /// <param name="channel">The channel.</param>
    public void Unlisten(string channel) => _bus.Unlisten(_sessionId, channel);

    /// <summary>Removes all of this session's subscriptions.</summary>
    public void UnlistenAll() => _bus.UnlistenAll(_sessionId);

    internal void Enqueue(WireNotification notification) => _queue.Writer.TryWrite(notification);

    /// <inheritdoc />
    public void Dispose()
    {
        _queue.Writer.TryComplete();
        _bus.RemoveSession(_sessionId);
    }
}
