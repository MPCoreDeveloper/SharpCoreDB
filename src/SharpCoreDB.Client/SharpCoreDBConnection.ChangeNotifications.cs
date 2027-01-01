// <copyright file="SharpCoreDBConnection.ChangeNotifications.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Client;

using System.Runtime.CompilerServices;
using Grpc.Core;
using SharpCoreDB.Server.Protocol;

/// <summary>Client-side operation filter for change subscriptions.</summary>
[Flags]
public enum ChangeKinds
{
    /// <summary>No operations.</summary>
    None = 0,
    /// <summary>Inserts.</summary>
    Insert = 1,
    /// <summary>Updates.</summary>
    Update = 2,
    /// <summary>Deletes.</summary>
    Delete = 4,
    /// <summary>Truncates.</summary>
    Truncate = 8,
    /// <summary>DDL.</summary>
    Ddl = 16,
    /// <summary>All operations.</summary>
    All = Insert | Update | Delete | Truncate | Ddl,
}

/// <summary>One change notification received from the server.</summary>
/// <param name="CommitSeq">Commit sequence assigned to the transaction.</param>
/// <param name="Database">Database name.</param>
/// <param name="Table">Table name.</param>
/// <param name="Operation">Insert/Update/Delete/Truncate/Ddl/ResyncRequired/Heartbeat.</param>
/// <param name="PrimaryKey">Primary key value, when known.</param>
/// <param name="OldValues">Old row image.</param>
/// <param name="NewValues">New row image.</param>
/// <param name="SubscriptionId">Subscription identifier.</param>
/// <param name="ResyncRequired">Whether a resync is required after dropped events.</param>
public sealed record ChangeRecord(
    long CommitSeq,
    string Database,
    string Table,
    string Operation,
    string? PrimaryKey,
    IReadOnlyDictionary<string, string> OldValues,
    IReadOnlyDictionary<string, string> NewValues,
    string SubscriptionId,
    bool ResyncRequired)
{
    internal static ChangeRecord FromProto(ChangeNotification notification) => new(
        notification.CommitSeq,
        notification.Database ?? string.Empty,
        notification.TableName ?? string.Empty,
        notification.Operation ?? string.Empty,
        string.IsNullOrEmpty(notification.PrimaryKey) ? null : notification.PrimaryKey,
        new Dictionary<string, string>(notification.OldValues, StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, string>(notification.NewValues, StringComparer.OrdinalIgnoreCase),
        notification.SubscriptionId ?? string.Empty,
        notification.ResyncRequired);
}

/// <summary>Handle for an OnChange background subscription.</summary>
public sealed class ChangeSubscriptionHandle : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts;
    private readonly Task _loop;

    internal ChangeSubscriptionHandle(CancellationTokenSource cts, Task loop)
    {
        _cts = cts;
        _loop = loop;
    }

    /// <summary>Gets the background subscription task for diagnostics.</summary>
    public Task Completion => _loop;

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            await _loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected on unsubscribe.
        }
        catch (RpcException)
        {
            // Stream already ended.
        }

        _cts.Dispose();
    }
}

/// <summary>Abstraction over the client SDK subscription methods, used by optional consumers such as the EventSourcing bridge.</summary>
public interface ISharpCoreDbChangeFeedSource
{
    /// <summary>Subscribes to committed changes on one table.</summary>
    IAsyncEnumerable<ChangeRecord> SubscribeAsync(
        string tableName,
        ChangeKinds kinds = ChangeKinds.All,
        string? predicate = null,
        IReadOnlyList<string>? columns = null,
        long resumeCommitSeq = 0,
        CancellationToken cancellationToken = default);

    /// <summary>Subscribes to a SELECT query (SqlDependency-style invalidation).</summary>
    IAsyncEnumerable<ChangeRecord> SubscribeQueryAsync(
        string query,
        ChangeKinds kinds = ChangeKinds.All,
        string? predicate = null,
        long resumeCommitSeq = 0,
        CancellationToken cancellationToken = default);
}

public sealed partial class SharpCoreDBConnection : ISharpCoreDbChangeFeedSource
{
    /// <summary>
    /// Subscribes to committed changes on one table. Use <see cref="OnChange(string, Func{ChangeRecord, Task}, ChangeKinds, string?, IReadOnlyList{string}?, long, CancellationToken)"/>
    /// for a callback wrapper or await this async stream directly.
    /// </summary>
    public async IAsyncEnumerable<ChangeRecord> SubscribeAsync(
        string tableName,
        ChangeKinds kinds = ChangeKinds.All,
        string? predicate = null,
        IReadOnlyList<string>? columns = null,
        long resumeCommitSeq = 0,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        var request = new SubscribeRequest
        {
            SessionId = SessionId ?? string.Empty,
            TableName = tableName,
            Operations = ToOperationString(kinds),
            Predicate = predicate ?? string.Empty,
            ResumeCommitSeq = resumeCommitSeq,
        };
        if (columns is { Count: > 0 })
        {
            request.Columns.AddRange(columns);
        }

        await foreach (var record in StreamAsync(request, cancellationToken).ConfigureAwait(false))
        {
            yield return record;
        }
    }

    /// <summary>Subscribes to a SELECT query (SqlDependency-style invalidation with predicate pre-filter).</summary>
    public async IAsyncEnumerable<ChangeRecord> SubscribeQueryAsync(
        string query,
        ChangeKinds kinds = ChangeKinds.All,
        string? predicate = null,
        long resumeCommitSeq = 0,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        var request = new SubscribeRequest
        {
            SessionId = SessionId ?? string.Empty,
            Query = query,
            Operations = ToOperationString(kinds),
            Predicate = predicate ?? string.Empty,
            ResumeCommitSeq = resumeCommitSeq,
        };

        await foreach (var record in StreamAsync(request, cancellationToken).ConfigureAwait(false))
        {
            yield return record;
        }
    }

    /// <summary>
    /// SqlDependency-style callback wrapper: invokes <paramref name="onChange"/> for each notification in a
    /// background task. Dispose the returned handle to unsubscribe.
    /// </summary>
    public ChangeSubscriptionHandle OnChange(
        string tableName,
        Func<ChangeRecord, Task> onChange,
        ChangeKinds kinds = ChangeKinds.All,
        string? predicate = null,
        IReadOnlyList<string>? columns = null,
        long resumeCommitSeq = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(onChange);

        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var loop = Task.Run(async () =>
        {
            await foreach (var record in SubscribeAsync(tableName, kinds, predicate, columns, resumeCommitSeq, cts.Token)
                               .ConfigureAwait(false))
            {
                await onChange(record).ConfigureAwait(false);
            }
        }, cts.Token);

        return new ChangeSubscriptionHandle(cts, loop);
    }

    /// <summary>Callback wrapper with a synchronous action.</summary>
    public ChangeSubscriptionHandle OnChange(
        string tableName,
        Action<ChangeRecord> onChange,
        ChangeKinds kinds = ChangeKinds.All,
        string? predicate = null,
        IReadOnlyList<string>? columns = null,
        long resumeCommitSeq = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onChange);
        return OnChange(
            tableName,
            record =>
            {
                onChange(record);
                return Task.CompletedTask;
            },
            kinds,
            predicate,
            columns,
            resumeCommitSeq,
            cancellationToken);
    }

    /// <summary>Explicitly unsubscribes from a subscription id returned by the server.</summary>
    public async Task<bool> UnsubscribeAsync(string subscriptionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subscriptionId);
        var client = RequireOpenClient();
        var response = await client.UnsubscribeAsync(
            new UnsubscribeRequest
            {
                SessionId = SessionId ?? string.Empty,
                SubscriptionId = subscriptionId,
            },
            headers: CreateAuthHeaders(),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return response.Success;
    }

    private async IAsyncEnumerable<ChangeRecord> StreamAsync(
        SubscribeRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var client = RequireOpenClient();
        using var call = client.Subscribe(request, headers: CreateAuthHeaders(), cancellationToken: cancellationToken);
        await foreach (var notification in call.ResponseStream.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return ChangeRecord.FromProto(notification);
        }
    }

    private static string ToOperationString(ChangeKinds kinds)
    {
        if (kinds == ChangeKinds.None)
        {
            return "All";
        }

        if ((kinds & ChangeKinds.All) == ChangeKinds.All)
        {
            return "All";
        }

        var parts = new List<string>();
        if (kinds.HasFlag(ChangeKinds.Insert)) parts.Add("Insert");
        if (kinds.HasFlag(ChangeKinds.Update)) parts.Add("Update");
        if (kinds.HasFlag(ChangeKinds.Delete)) parts.Add("Delete");
        if (kinds.HasFlag(ChangeKinds.Truncate)) parts.Add("Truncate");
        if (kinds.HasFlag(ChangeKinds.Ddl)) parts.Add("Ddl");
        return string.Join(',', parts);
    }
}
