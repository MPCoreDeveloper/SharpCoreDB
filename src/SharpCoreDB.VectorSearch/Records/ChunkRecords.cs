// <copyright file="ChunkRecords.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore records.rs.
// </copyright>

namespace SharpCoreDB.VectorSearch.Records;

using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using SharpCoreDB.Serialization;
using SharpCoreDB.VectorSearch.Artifacts;

/// <summary>
/// One stored chunk, as it will be returned with a hit. Holds the stable source path, source id,
/// node id, ordinal, text and text hash, so a historical exact-version read is answerable from the
/// artifact alone — without consulting mutable source metadata.
/// </summary>
public sealed record ChunkRecord
{
    /// <summary>The chunk identifier.</summary>
    [JsonRequired]
    public string ChunkId { get; init; } = string.Empty;

    /// <summary>The stable source identifier.</summary>
    [JsonRequired]
    public string SourceId { get; init; } = string.Empty;

    /// <summary>The stable source path.</summary>
    [JsonRequired]
    public string SourcePath { get; init; } = string.Empty;

    /// <summary>Optional node identifier (e.g. a graph node).</summary>
    public string? NodeId { get; init; }

    /// <summary>The chunk's ordinal within its source.</summary>
    [JsonRequired]
    public uint Ordinal { get; init; }

    /// <summary>The chunk text.</summary>
    [JsonRequired]
    public string Text { get; init; } = string.Empty;

    /// <summary>Lowercase hex SHA-256 of <see cref="Text"/>, so a hit can be shown to be the indexed bytes.</summary>
    [JsonRequired]
    public string TextSha256 { get; init; } = string.Empty;

    /// <summary>
    /// Optional per-chunk metadata (source revision, page number, language, ACL tags…), so a hit
    /// carries what it needs without a mutable catalog lookup. Absent — not empty — when a chunk has
    /// none, and written in ordinal key order, so two builds of the same content produce the same
    /// bytes. Requires records format <c>sharpcoredb-records@2</c>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}

/// <summary>The serialized pair: the JSON-Lines body and the fixed-width offset index.</summary>
public sealed record RecordsBlob(byte[] Body, byte[] Index);

/// <summary>
/// The record store: a length-prefixed JSON-Lines body plus a fixed-width offset index, so record N is
/// reachable in O(1) without parsing the whole body.
/// </summary>
/// <remarks>
/// Two formats exist. <c>sharpcoredb-records@1</c> is the original shape and cannot carry the optional
/// per-chunk <see cref="ChunkRecord.Metadata"/> map; <c>sharpcoredb-records@2</c> adds it and omits the
/// member when absent. The declared format lives in the artifact's build plan, never in the bytes, so a
/// reader handed a v1 body reads it as v1 and refuses a metadata map a v1 writer never wrote.
/// </remarks>
public static class ChunkRecords
{
    /// <summary>The original records format: no metadata map.</summary>
    public const string FormatV1 = "sharpcoredb-records@1";

    /// <summary>The current records format: an optional, key-sorted metadata map.</summary>
    public const string FormatV2 = "sharpcoredb-records@2";

    /// <summary>The format this writer produces.</summary>
    public const string CurrentFormat = FormatV2;

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = false };

    /// <summary>Serialize records in the current format, in the given order (order is preserved exactly).</summary>
    public static RecordsBlob Write(IReadOnlyList<ChunkRecord> records) => Write(records, CurrentFormat);

    /// <summary>Serialize records in the named format, in the given order (order is preserved exactly).</summary>
    /// <exception cref="ArtifactException">The format is unknown, or a v1 body would carry metadata.</exception>
    public static RecordsBlob Write(IReadOnlyList<ChunkRecord> records, string format)
    {
        ArgumentNullException.ThrowIfNull(records);
        ValidateFormat(format);

        bool allowsMetadata = string.Equals(format, FormatV2, StringComparison.Ordinal);
        var body = new List<byte>(records.Count * 64);
        var index = new byte[records.Count * sizeof(long)];

        for (int i = 0; i < records.Count; i++)
        {
            ChunkRecord record = Normalize(records[i]);
            if (!allowsMetadata && record.Metadata is { Count: > 0 })
            {
                throw ArtifactException.Invalid(
                    $"record {record.ChunkId} carries metadata, which {FormatV1} cannot express");
            }

            BinaryPrimitives.WriteInt64LittleEndian(index.AsSpan(i * sizeof(long)), body.Count);

            byte[] line = JsonSerializer.SerializeToUtf8Bytes(record, Options);
            if (line.AsSpan().IndexOf((byte)'\n') >= 0)
            {
                // A newline here would silently shift every later offset.
                throw ArtifactException.Invalid($"record {record.ChunkId} serialized with an embedded newline");
            }

            body.AddRange(line);
            body.Add((byte)'\n');
        }

        return new RecordsBlob([.. body], index);
    }

    /// <summary>Read every record back from a body in the current format.</summary>
    public static IReadOnlyList<ChunkRecord> Read(byte[] body, byte[] index) => Read(body, index, CurrentFormat);

    /// <summary>
    /// Read every record back from a body in the named format. Validates the index against the body
    /// rather than trusting either: both arrive from an untrusted store.
    /// </summary>
    /// <exception cref="ArtifactException">The format is unknown, the index disagrees with the body, or
    /// a v1 body carries a metadata map.</exception>
    public static IReadOnlyList<ChunkRecord> Read(byte[] body, byte[] index, string format)
    {
        try
        {
            return ReadCore(body, index, format);
        }
        catch (InvalidBinaryRangeException e)
        {
            throw ArtifactException.Integrity(e.Message);
        }
    }

    private static IReadOnlyList<ChunkRecord> ReadCore(byte[] body, byte[] index, string format)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(index);
        ValidateFormat(format);

        bool metadataAllowed = string.Equals(format, FormatV2, StringComparison.Ordinal);

        if (index.Length % sizeof(long) != 0)
        {
            throw ArtifactException.Integrity($"record index is {index.Length} bytes, not a multiple of 8");
        }

        int count = index.Length / sizeof(long);
        var records = new List<ChunkRecord>(Math.Min(count, 4096));

        for (int i = 0; i < count; i++)
        {
            long start = CheckedBytes.LeI64At(index, (long)i * sizeof(long), $"record {i} offset");
            if (start < 0 || start > body.Length)
            {
                throw ArtifactException.Integrity($"record {i} starts at {start}, past the {body.Length}-byte body");
            }

            int end = Array.IndexOf(body, (byte)'\n', (int)start);
            if (end < 0)
            {
                throw ArtifactException.Integrity($"record {i} has no terminator");
            }

            try
            {
                ChunkRecord record = JsonSerializer.Deserialize<ChunkRecord>(
                        CheckedBytes.SliceAt(body, start, end - start, $"record {i}"), Options)
                    ?? throw ArtifactException.Integrity($"record {i} is empty");

                if (!metadataAllowed && record.Metadata is { Count: > 0 })
                {
                    throw ArtifactException.Integrity(
                        $"record {i} carries metadata, but the artifact declares {FormatV1}");
                }

                records.Add(record);
            }
            catch (JsonException e)
            {
                throw ArtifactException.Integrity($"record {i} does not parse: {e.Message}");
            }
        }

        return records;
    }

    private static void ValidateFormat(string format)
    {
        if (!string.Equals(format, FormatV1, StringComparison.Ordinal) &&
            !string.Equals(format, FormatV2, StringComparison.Ordinal))
        {
            throw ArtifactException.Unsupported(
                $"records format '{format}' is not one of {FormatV1} / {FormatV2}");
        }
    }

    /// <summary>
    /// Empty metadata is absence, and metadata keys are sorted, so two builds of the same content
    /// produce the same bytes regardless of the dictionary the caller happened to pass.
    /// </summary>
    private static ChunkRecord Normalize(ChunkRecord record)
    {
        if (record.Metadata is not { Count: > 0 } metadata)
        {
            return record.Metadata is null ? record : record with { Metadata = null };
        }

        var sorted = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> entry in metadata)
        {
            sorted[entry.Key] = entry.Value;
        }

        return record with { Metadata = sorted };
    }
}
