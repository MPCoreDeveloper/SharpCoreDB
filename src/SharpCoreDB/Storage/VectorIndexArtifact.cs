// <copyright file="VectorIndexArtifact.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Storage;

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using SharpCoreDB.Interfaces;

/// <summary>
/// The envelope the engine stores around a vector index artifact: the payload a vector-search implementation produced,
/// plus what the engine needs to decide whether that artifact is still <b>true</b>.
/// <para>
/// The payload is opaque here — only the implementation that serialized the index knows its format. What the engine owns
/// is the fingerprint of the vectors the index was built from: a graph that no longer matches the table answers with
/// neighbours that are not nearest, which is worse than not having one. On open the fingerprint is recomputed and a
/// non-matching artifact is discarded, so the query falls back to a full scan instead of trusting stale data.
/// </para>
/// <para>
/// Issue #961 adds a second guard beside the fingerprint: the <b>identity of the engine</b> that built the payload (id
/// and revision — <c>diskann</c> / <c>1.0.0-csharp-vamana</c>) and the <b>parameter map</b> the declared definition
/// carried (<c>USING DISKANN ( max_neighbors = 64, … )</c>). An artifact that another engine wrote, or that a
/// definition with other parameters wrote, is discarded rather than restored. Format v1 — which carried neither — is
/// still read: it only ever held an HNSW graph, and HNSW declares no parameters.
/// </para>
/// </summary>
internal sealed class VectorIndexArtifact
{
    private const byte LegacyFormatVersion = 1;
    private const byte FormatVersion = 2;
    private const int FingerprintLength = 32;

    /// <summary>A parameter map never holds more entries than the DDL knows keys; a larger count is not ours.</summary>
    private const int MaxParameterCount = 1024;

    private VectorIndexArtifact(
        string indexType,
        string? engineId,
        string? engineRevision,
        IReadOnlyDictionary<string, string>? parameters,
        long rowCount,
        byte[] fingerprint,
        byte[] payload)
    {
        this.IndexType = indexType;
        this.EngineId = engineId;
        this.EngineRevision = engineRevision;
        this.Parameters = parameters;
        this.RowCount = rowCount;
        this.Fingerprint = fingerprint;
        this.Payload = payload;
    }

    private static ReadOnlySpan<byte> Magic => "SCVEC"u8;

    /// <summary>Gets the declared index type the payload was built for (<c>HNSW</c>, <c>DISKANN</c>, …).</summary>
    internal string IndexType { get; }

    /// <summary>Gets the id of the engine that built the payload, or <see langword="null"/> for a v1 artifact.</summary>
    internal string? EngineId { get; }

    /// <summary>Gets the revision of the engine that built the payload, or <see langword="null"/> for a v1 artifact.</summary>
    internal string? EngineRevision { get; }

    /// <summary>Gets the canonical parameter map of the declaration, or <see langword="null"/> when it named none.</summary>
    internal IReadOnlyDictionary<string, string>? Parameters { get; }

    /// <summary>Gets the number of rows the build read.</summary>
    internal long RowCount { get; }

    /// <summary>Gets the fingerprint of the vectors the build consumed.</summary>
    internal byte[] Fingerprint { get; }

    /// <summary>Gets the opaque payload.</summary>
    internal byte[] Payload { get; }

    /// <summary>Creates an artifact from a payload and the rows it was built from.</summary>
    /// <param name="indexType">The declared index type.</param>
    /// <param name="identity">The engine that built the payload, or <see langword="null"/> when it is not known.</param>
    /// <param name="parameters">The declared parameter map, or <see langword="null"/> when the statement named none.</param>
    /// <param name="columnName">The vector column.</param>
    /// <param name="rows">The rows the build read, in order.</param>
    /// <param name="payload">The implementation's serialized index.</param>
    internal static VectorIndexArtifact Create(
        string indexType,
        VectorIndexIdentity? identity,
        IReadOnlyDictionary<string, string>? parameters,
        string columnName,
        IReadOnlyList<Dictionary<string, object>> rows,
        byte[] payload)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(indexType);
        ArgumentException.ThrowIfNullOrWhiteSpace(columnName);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(payload);

        return new VectorIndexArtifact(
            indexType,
            identity?.EngineId,
            identity?.EngineRevision,
            CanonicalParameters(parameters),
            rows.Count,
            ComputeFingerprint(rows, columnName),
            payload);
    }

    /// <summary>Whether this artifact was built from exactly the vectors the table holds now.</summary>
    /// <param name="rows">The table's current rows.</param>
    /// <param name="columnName">The vector column.</param>
    internal bool Matches(IReadOnlyList<Dictionary<string, object>> rows, string columnName) =>
        rows.Count == this.RowCount &&
        ComputeFingerprint(rows, columnName).AsSpan().SequenceEqual(this.Fingerprint);

    /// <summary>
    /// Whether this artifact still answers for the <b>declared definition</b> — the same index type, the same parameter
    /// map and, when both sides name one, the same engine revision (issue #961).
    /// </summary>
    /// <param name="algorithm">The declared index type (<c>FLAT</c>, <c>HNSW</c>, <c>DISKANN</c>).</param>
    /// <param name="parameters">The declared parameter map, or <see langword="null"/> when it names none.</param>
    /// <param name="expectedEngine">
    /// What the optimizer says the engine is now, or <see langword="null"/> when it does not describe its engines — a
    /// custom optimizer keeps the pre-#961 rule, in which the type and the fingerprint alone decide.
    /// </param>
    /// <returns><see langword="true"/> when the artifact may be restored for this definition.</returns>
    internal bool MatchesDefinition(
        string? algorithm,
        IReadOnlyDictionary<string, string>? parameters,
        VectorIndexIdentity? expectedEngine)
    {
        if (!string.Equals(this.IndexType, algorithm ?? string.Empty, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!SameParameters(this.Parameters, parameters))
        {
            return false;
        }

        // An artifact that names its engine must name the expected one. A v1 artifact names none (the pre-#961 shape),
        // and so keeps the older rule: the declared type and the vector fingerprint decide.
        if (this.EngineId is { Length: > 0 } engineId && expectedEngine is not null)
        {
            return string.Equals(engineId, expectedEngine.EngineId, StringComparison.Ordinal) &&
                string.Equals(this.EngineRevision ?? string.Empty, expectedEngine.EngineRevision, StringComparison.Ordinal);
        }

        return true;
    }

    /// <summary>Serializes the envelope (format v2).</summary>
    internal byte[] ToBytes()
    {
        using var stream = new MemoryStream();

        stream.Write(Magic);
        stream.WriteByte(FormatVersion);

        WriteText(stream, this.IndexType);
        WriteText(stream, this.EngineId ?? string.Empty);
        WriteText(stream, this.EngineRevision ?? string.Empty);

        IReadOnlyDictionary<string, string> parameters = this.Parameters ?? EmptyParameters;
        WriteI32(stream, parameters.Count);
        foreach (var pair in parameters)
        {
            WriteText(stream, pair.Key);
            WriteText(stream, pair.Value);
        }

        WriteI64(stream, this.RowCount);
        stream.Write(this.Fingerprint);
        WriteI32(stream, this.Payload.Length);
        stream.Write(this.Payload);

        return stream.ToArray();
    }

    /// <summary>Parses an envelope — format v2, or the v1 shape a 2.3.x database wrote.</summary>
    /// <param name="bytes">The stored bytes.</param>
    /// <returns>The artifact, or <see langword="null"/> when the bytes are not an artifact this build can read.</returns>
    internal static VectorIndexArtifact? TryParse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 6 || !bytes[..5].SequenceEqual(Magic))
        {
            return null;
        }

        return bytes[5] switch
        {
            LegacyFormatVersion => TryParseLegacy(bytes),
            FormatVersion => TryParseCurrent(bytes),
            _ => null,
        };
    }

    /// <summary>Parses the v1 envelope: no engine identity and no parameter map.</summary>
    /// <param name="bytes">The stored bytes.</param>
    /// <returns>The artifact, or <see langword="null"/> when the bytes are not a v1 envelope.</returns>
    private static VectorIndexArtifact? TryParseLegacy(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 8 + 8 + FingerprintLength + 4)
        {
            return null;
        }

        var typeLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes[6..]);
        if (bytes.Length < 8 + typeLength + 8 + FingerprintLength + 4)
        {
            return null;
        }

        var indexType = Encoding.UTF8.GetString(bytes.Slice(8, typeLength));
        var offset = 8 + typeLength;
        var rowCount = BinaryPrimitives.ReadInt64LittleEndian(bytes[offset..]);
        offset += 8;
        var fingerprint = bytes.Slice(offset, FingerprintLength).ToArray();
        offset += FingerprintLength;
        var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(bytes[offset..]);
        offset += 4;

        if (payloadLength < 0 || bytes.Length < offset + payloadLength)
        {
            return null;
        }

        return new VectorIndexArtifact(
            indexType,
            engineId: null,
            engineRevision: null,
            parameters: null,
            rowCount,
            fingerprint,
            bytes.Slice(offset, payloadLength).ToArray());
    }

    /// <summary>Parses the v2 envelope: index type, engine identity, parameter map, row count, fingerprint, payload.</summary>
    /// <param name="bytes">The stored bytes.</param>
    /// <returns>The artifact, or <see langword="null"/> when a declared length runs past the bytes.</returns>
    private static VectorIndexArtifact? TryParseCurrent(ReadOnlySpan<byte> bytes)
    {
        int cursor = 6;
        if (!TryReadText(bytes, ref cursor, out var indexType) ||
            !TryReadText(bytes, ref cursor, out var engineId) ||
            !TryReadText(bytes, ref cursor, out var engineRevision) ||
            !TryReadI32(bytes, ref cursor, out int parameterCount) ||
            parameterCount < 0 ||
            parameterCount > MaxParameterCount)
        {
            return null;
        }

        Dictionary<string, string>? parameters = parameterCount == 0
            ? null
            : new Dictionary<string, string>(parameterCount, StringComparer.Ordinal);
        for (int i = 0; i < parameterCount; i++)
        {
            if (!TryReadText(bytes, ref cursor, out var key) || !TryReadText(bytes, ref cursor, out var value))
            {
                return null;
            }

            parameters![key] = value;
        }

        if (bytes.Length - cursor < 8 + FingerprintLength + 4)
        {
            return null;
        }

        long rowCount = BinaryPrimitives.ReadInt64LittleEndian(bytes[cursor..]);
        cursor += 8;
        var fingerprint = bytes.Slice(cursor, FingerprintLength).ToArray();
        cursor += FingerprintLength;
        if (!TryReadI32(bytes, ref cursor, out int payloadLength) ||
            payloadLength < 0 ||
            bytes.Length - cursor < payloadLength)
        {
            return null;
        }

        return new VectorIndexArtifact(
            indexType,
            engineId.Length == 0 ? null : engineId,
            engineRevision.Length == 0 ? null : engineRevision,
            parameters,
            rowCount,
            fingerprint,
            bytes.Slice(cursor, payloadLength).ToArray());
    }

    /// <summary>Writes a UTF-8 string with its two-byte length prefix.</summary>
    /// <param name="stream">The stream to write to.</param>
    /// <param name="text">The text.</param>
    private static void WriteText(Stream stream, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > ushort.MaxValue)
        {
            throw new InvalidOperationException(
                $"a vector index artifact field is {bytes.Length} bytes, longer than its two-byte length allows");
        }

        Span<byte> length = stackalloc byte[sizeof(ushort)];
        BinaryPrimitives.WriteUInt16LittleEndian(length, (ushort)bytes.Length);
        stream.Write(length);
        stream.Write(bytes);
    }

    /// <summary>Writes a little-endian 32-bit integer.</summary>
    /// <param name="stream">The stream to write to.</param>
    /// <param name="value">The value.</param>
    private static void WriteI32(Stream stream, int value)
    {
        Span<byte> buffer = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, value);
        stream.Write(buffer);
    }

    /// <summary>Writes a little-endian 64-bit integer.</summary>
    /// <param name="stream">The stream to write to.</param>
    /// <param name="value">The value.</param>
    private static void WriteI64(Stream stream, long value)
    {
        Span<byte> buffer = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(buffer, value);
        stream.Write(buffer);
    }

    /// <summary>Reads a UTF-8 string with its two-byte length prefix.</summary>
    /// <param name="bytes">The envelope.</param>
    /// <param name="cursor">The read position; advanced past the text.</param>
    /// <param name="text">The text that was read.</param>
    /// <returns><see langword="true"/> when a complete text was read.</returns>
    private static bool TryReadText(ReadOnlySpan<byte> bytes, ref int cursor, out string text)
    {
        text = string.Empty;
        if (bytes.Length - cursor < sizeof(ushort))
        {
            return false;
        }

        int length = BinaryPrimitives.ReadUInt16LittleEndian(bytes[cursor..]);
        cursor += sizeof(ushort);
        if (bytes.Length - cursor < length)
        {
            return false;
        }

        text = Encoding.UTF8.GetString(bytes.Slice(cursor, length));
        cursor += length;
        return true;
    }

    /// <summary>Reads a little-endian 32-bit integer.</summary>
    /// <param name="bytes">The envelope.</param>
    /// <param name="cursor">The read position; advanced past the value.</param>
    /// <param name="value">The value that was read.</param>
    /// <returns><see langword="true"/> when a complete value was read.</returns>
    private static bool TryReadI32(ReadOnlySpan<byte> bytes, ref int cursor, out int value)
    {
        value = 0;
        if (bytes.Length - cursor < sizeof(int))
        {
            return false;
        }

        value = BinaryPrimitives.ReadInt32LittleEndian(bytes[cursor..]);
        cursor += sizeof(int);
        return true;
    }

    /// <summary>A parameter map with no entries, shared so a read of a v2 envelope with no knobs allocates nothing.</summary>
    private static readonly IReadOnlyDictionary<string, string> EmptyParameters =
        new Dictionary<string, string>(0, StringComparer.Ordinal);

    /// <summary>
    /// Brings a declared parameter map into the canonical shape the envelope stores: lower-case keys in ordinal order.
    /// </summary>
    /// <param name="parameters">The declared map, or <see langword="null"/>.</param>
    /// <returns>The canonical map, or <see langword="null"/> when nothing was named.</returns>
    private static IReadOnlyDictionary<string, string>? CanonicalParameters(IReadOnlyDictionary<string, string>? parameters)
    {
        if (parameters is null || parameters.Count == 0)
        {
            return null;
        }

        var canonical = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in parameters)
        {
            canonical[pair.Key.ToLowerInvariant()] = pair.Value;
        }

        return canonical;
    }

    /// <summary>
    /// Whether the recorded parameter map and the declared one name the same knobs with the same values. An absent map
    /// and an empty map are the same statement.
    /// </summary>
    /// <param name="recorded">The map stored in the envelope.</param>
    /// <param name="declared">The map the definition carries.</param>
    /// <returns><see langword="true"/> when the two describe the same parameters.</returns>
    private static bool SameParameters(
        IReadOnlyDictionary<string, string>? recorded,
        IReadOnlyDictionary<string, string>? declared)
    {
        int recordedCount = recorded?.Count ?? 0;
        if (recordedCount != (declared?.Count ?? 0))
        {
            return false;
        }

        if (recordedCount == 0)
        {
            return true;
        }

        foreach (var pair in recorded!)
        {
            var match = declared!.FirstOrDefault(
                other => string.Equals(other.Key, pair.Key, StringComparison.OrdinalIgnoreCase));
            if (match.Key is null || !string.Equals(match.Value, pair.Value, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The fingerprint of a vector column's current content, in row order.</summary>
    /// <remarks>
    /// It covers the vectors and nothing else, so an insert, a delete or an edited embedding changes it while an update of an
    /// unrelated column does not — which a table-wide counter could not tell apart. Both ends of a round-trip use this same
    /// function, so only its consistency matters.
    /// </remarks>
    internal static byte[] ComputeFingerprint(IReadOnlyList<Dictionary<string, object>> rows, string columnName)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        Span<byte> marker = stackalloc byte[1];
        foreach (var row in rows)
        {
            var present = row.TryGetValue(columnName, out var value) && value is not null and not DBNull;
            marker[0] = present ? (byte)1 : (byte)0;
            hash.AppendData(marker);

            if (!present)
            {
                continue;
            }

            switch (value)
            {
                case float[] floats:
                    hash.AppendData(MemoryMarshal.AsBytes(floats.AsSpan()));
                    break;
                case byte[] bytes:
                    hash.AppendData(bytes);
                    break;
                default:
                    hash.AppendData(Encoding.UTF8.GetBytes(
                        Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty));
                    break;
            }
        }

        return hash.GetHashAndReset();
    }
}
