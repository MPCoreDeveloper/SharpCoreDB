// <copyright file="VectorIndexArtifact.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Storage;

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

/// <summary>
/// The envelope the engine stores around a vector index artifact: the payload a vector-search implementation produced, plus
/// what the engine needs to decide whether that artifact is still <b>true</b>.
/// <para>
/// The payload is opaque here — only the implementation that serialized the index knows its format. What the engine owns is
/// the fingerprint of the vectors the index was built from: a graph that no longer matches the table answers with
/// neighbours that are not nearest, which is worse than not having one. On open the fingerprint is recomputed and a
/// non-matching artifact is discarded, so the query falls back to a full scan instead of trusting stale data.
/// </para>
/// </summary>
internal sealed class VectorIndexArtifact
{
    private const byte FormatVersion = 1;
    private const int FingerprintLength = 32;

    private VectorIndexArtifact(string indexType, long rowCount, byte[] fingerprint, byte[] payload)
    {
        this.IndexType = indexType;
        this.RowCount = rowCount;
        this.Fingerprint = fingerprint;
        this.Payload = payload;
    }

    private static ReadOnlySpan<byte> Magic => "SCVEC"u8;

    /// <summary>Gets the declared index type the payload was built for (<c>HNSW</c>, …).</summary>
    internal string IndexType { get; }

    /// <summary>Gets the number of rows the build read.</summary>
    internal long RowCount { get; }

    /// <summary>Gets the fingerprint of the vectors the build consumed.</summary>
    internal byte[] Fingerprint { get; }

    /// <summary>Gets the opaque payload.</summary>
    internal byte[] Payload { get; }

    /// <summary>Creates an artifact from a payload and the rows it was built from.</summary>
    /// <param name="indexType">The declared index type.</param>
    /// <param name="columnName">The vector column.</param>
    /// <param name="rows">The rows the build read, in order.</param>
    /// <param name="payload">The implementation's serialized index.</param>
    internal static VectorIndexArtifact Create(
        string indexType,
        string columnName,
        IReadOnlyList<Dictionary<string, object>> rows,
        byte[] payload)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(indexType);
        ArgumentException.ThrowIfNullOrWhiteSpace(columnName);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(payload);

        return new VectorIndexArtifact(indexType, rows.Count, ComputeFingerprint(rows, columnName), payload);
    }

    /// <summary>Whether this artifact was built from exactly the vectors the table holds now.</summary>
    /// <param name="rows">The table's current rows.</param>
    /// <param name="columnName">The vector column.</param>
    internal bool Matches(IReadOnlyList<Dictionary<string, object>> rows, string columnName) =>
        rows.Count == this.RowCount &&
        ComputeFingerprint(rows, columnName).AsSpan().SequenceEqual(this.Fingerprint);

    /// <summary>Serializes the envelope.</summary>
    internal byte[] ToBytes()
    {
        var typeBytes = Encoding.UTF8.GetBytes(this.IndexType);
        var buffer = new byte[8 + typeBytes.Length + 8 + FingerprintLength + 4 + this.Payload.Length];
        var span = buffer.AsSpan();

        Magic.CopyTo(span);
        span[5] = FormatVersion;
        BinaryPrimitives.WriteUInt16LittleEndian(span[6..], (ushort)typeBytes.Length);
        typeBytes.CopyTo(span[8..]);

        var offset = 8 + typeBytes.Length;
        BinaryPrimitives.WriteInt64LittleEndian(span[offset..], this.RowCount);
        offset += 8;
        this.Fingerprint.CopyTo(span[offset..]);
        offset += FingerprintLength;
        BinaryPrimitives.WriteInt32LittleEndian(span[offset..], this.Payload.Length);
        offset += 4;
        this.Payload.CopyTo(span[offset..]);

        return buffer;
    }

    /// <summary>Parses an envelope.</summary>
    /// <param name="bytes">The stored bytes.</param>
    /// <returns>The artifact, or <see langword="null"/> when the bytes are not an artifact this build can read.</returns>
    internal static VectorIndexArtifact? TryParse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 8 + 8 + FingerprintLength + 4 ||
            !bytes[..5].SequenceEqual(Magic) ||
            bytes[5] != FormatVersion)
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

        return new VectorIndexArtifact(indexType, rowCount, fingerprint, bytes.Slice(offset, payloadLength).ToArray());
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
