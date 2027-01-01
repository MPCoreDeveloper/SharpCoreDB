// <copyright file="ChangeFeedEventMapping.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See file LICENSE in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EventSourcing;

using System.Text.Json;
using SharpCoreDB.Client;

/// <summary>Event type names used when table changes are mapped into an event store.</summary>
public static class ChangeFeedEventTypes
{
    /// <summary>A row was inserted.</summary>
    public const string RowInserted = "TableRowInserted";
    /// <summary>A row was updated.</summary>
    public const string RowUpdated = "TableRowUpdated";
    /// <summary>A row was deleted.</summary>
    public const string RowDeleted = "TableRowDeleted";
    /// <summary>A table was truncated.</summary>
    public const string TableTruncated = "TableTruncated";
    /// <summary>A DDL statement changed the table or database structure.</summary>
    public const string SchemaChanged = "SchemaChanged";
    /// <summary>A generic table change (unknown operation).</summary>
    public const string TableChanged = "TableChanged";

    /// <summary>Maps a change operation string to a stable event type.</summary>
    public static string ForOperation(string? operation) => operation?.ToLowerInvariant() switch
    {
        "insert" => RowInserted,
        "update" => RowUpdated,
        "delete" => RowDeleted,
        "truncate" => TableTruncated,
        "ddl" => SchemaChanged,
        _ => TableChanged,
    };
}

/// <summary>JSON payload written for a mapped table change.</summary>
/// <param name="SchemaVersion">Payload schema version (currently 1).</param>
/// <param name="Database">Database name.</param>
/// <param name="Table">Table name.</param>
/// <param name="Operation">Source operation string.</param>
/// <param name="PrimaryKey">Primary key value, when known.</param>
/// <param name="OldValues">Old row image.</param>
/// <param name="NewValues">New row image.</param>
/// <param name="CommitSeq">Server commit sequence.</param>
/// <param name="SubscriptionId">Server subscription identifier.</param>
/// <param name="ResyncRequired">Whether the source signalled a resync requirement.</param>
public sealed record ChangeFeedEventPayload(
    int SchemaVersion,
    string Database,
    string Table,
    string Operation,
    string? PrimaryKey,
    IReadOnlyDictionary<string, string> OldValues,
    IReadOnlyDictionary<string, string> NewValues,
    long CommitSeq,
    string SubscriptionId,
    bool ResyncRequired);

/// <summary>JSON metadata written beside a mapped change event for ordering and idempotency.</summary>
/// <param name="SchemaVersion">Metadata schema version (currently 1).</param>
/// <param name="CommitSeq">Server commit sequence.</param>
/// <param name="Operation">Source operation string.</param>
/// <param name="SubscriptionId">Server subscription identifier.</param>
/// <param name="ResyncRequired">Whether the source signalled a resync requirement.</param>
public sealed record ChangeFeedEventMetadata(
    int SchemaVersion,
    long CommitSeq,
    string Operation,
    string SubscriptionId,
    bool ResyncRequired);

/// <summary>Maps server <see cref="ChangeRecord"/>s to appendable event-store entries.</summary>
public static class ChangeFeedEventMapper
{
    /// <summary>Current payload/metadata schema version.</summary>
    public const int SchemaVersion = 1;

    /// <summary>Creates the deterministic event stream id for a database table.</summary>
    public static EventStreamId GetStreamId(string database, string table)
    {
        var db = SanitizePart(database, "default");
        var tbl = SanitizePart(table, "table");
        return new EventStreamId($"changes:{db}:{tbl}");
    }

    /// <summary>Maps one change record to an append entry.</summary>
    public static EventAppendEntry Map(ChangeRecord change, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(change);
        var provider = timeProvider ?? TimeProvider.System;
        var payload = new ChangeFeedEventPayload(
            SchemaVersion,
            change.Database,
            change.Table,
            change.Operation,
            change.PrimaryKey,
            new Dictionary<string, string>(change.OldValues, StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, string>(change.NewValues, StringComparer.OrdinalIgnoreCase),
            change.CommitSeq,
            change.SubscriptionId,
            change.ResyncRequired);
        var metadata = new ChangeFeedEventMetadata(
            SchemaVersion,
            change.CommitSeq,
            change.Operation,
            change.SubscriptionId,
            change.ResyncRequired);
        return new EventAppendEntry(
            ChangeFeedEventTypes.ForOperation(change.Operation),
            JsonSerializer.SerializeToUtf8Bytes(payload),
            JsonSerializer.SerializeToUtf8Bytes(metadata),
            provider.GetUtcNow());
    }

    /// <summary>Reads mapped metadata from an envelope, returning null when the envelope is not a change event.</summary>
    public static ChangeFeedEventMetadata? ReadMetadata(EventEnvelope envelope)
    {
        if (envelope.Metadata.IsEmpty)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<ChangeFeedEventMetadata>(envelope.Metadata.Span);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Reads the source commit sequence from an envelope, or null when not present.</summary>
    public static long? ReadCommitSequence(EventEnvelope envelope) => ReadMetadata(envelope)?.CommitSeq;

    private static string SanitizePart(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var chars = value.Trim().Select(static c =>
            char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_').ToArray();
        return chars.Length == 0 ? fallback : new string(chars);
    }
}
