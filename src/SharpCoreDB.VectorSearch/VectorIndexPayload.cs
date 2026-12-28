// <copyright file="VectorIndexPayload.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.VectorSearch;

using System.Text;

/// <summary>
/// The envelope a serialized vector index travels in (issue #963, T027): the engine's own graph bytes together with the
/// id → row-key map the manager maintains.
/// <para>
/// The graph names its vectors by index id, and a write path appends ids in the order the rows arrive (issue #963), so
/// after an insert the ids no longer line up with the table's row order — a restore that re-read the keys from the table
/// would resolve the wrong rows, or none. The map is therefore carried beside the graph. It is the manager's private
/// format, opaque to the engine exactly as the graph bytes are, and a payload without the envelope (an artifact a
/// previous version wrote) decodes as "no map recorded" so the older rule still applies.
/// </para>
/// </summary>
internal static class VectorIndexPayload
{
    /// <summary>The four bytes that mark a payload that carries the row-key map.</summary>
    private static readonly byte[] Magic = [(byte)'S', (byte)'C', (byte)'K', (byte)'M'];

    /// <summary>The envelope version.</summary>
    private const byte Version = 1;

    /// <summary>
    /// Wraps graph bytes with the id → row-key map of the index (issue #963).
    /// </summary>
    /// <param name="graph">The engine's serialized graph, or <see langword="null"/> when it has no stored form.</param>
    /// <param name="keys">The id → row-key map, or <see langword="null"/> when the index carries none.</param>
    /// <returns>The payload to persist, or <see langword="null"/> when there is nothing to persist.</returns>
    internal static byte[]? Encode(byte[]? graph, object[]? keys)
    {
        if (graph is null)
        {
            return null;
        }

        if (keys is null)
        {
            // A table without a key: no map to carry, and the graph is the payload it always was.
            return graph;
        }

        using var buffer = new MemoryStream(graph.Length + (keys.Length * 8) + 32);
        using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(Magic);
            writer.Write(Version);
            writer.Write(keys.Length);
            for (int id = 0; id < keys.Length; id++)
            {
                // A removed row keeps its slot (its id is a position), so the marker has to survive the round trip:
                // without it a restored index would resolve that id to whatever row happens to sit there.
                writer.Write(keys[id] is null);
                writer.Write(Convert.ToString(keys[id], System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty);
            }

            writer.Write(graph.Length);
            writer.Write(graph);
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// Splits a payload back into the graph bytes and the row-key map, when it carries one (issue #963).
    /// </summary>
    /// <param name="payload">The bytes <see cref="Encode"/> produced — or an artifact a previous version wrote.</param>
    /// <param name="keys">The id → row-key map, or <see langword="null"/> when the payload carries none.</param>
    /// <returns>The graph bytes the engine codec reads.</returns>
    internal static byte[] Decode(byte[] payload, out object[]? keys)
    {
        keys = null;
        if (payload.Length < Magic.Length + 1 || !payload.AsSpan(0, Magic.Length).SequenceEqual(Magic))
        {
            // An older artifact: the graph bytes are the whole payload.
            return payload;
        }

        using var buffer = new MemoryStream(payload, writable: false);
        using var reader = new BinaryReader(buffer, Encoding.UTF8);
        reader.ReadBytes(Magic.Length);
        if (reader.ReadByte() != Version)
        {
            throw new InvalidOperationException("The vector index payload names a format version this build does not read");
        }

        int count = reader.ReadInt32();
        if (count < 0 || count > payload.Length)
        {
            throw new InvalidOperationException("The vector index payload names a row-key count it cannot hold");
        }

        var map = new object[count];
        for (int id = 0; id < count; id++)
        {
            bool removed = reader.ReadBoolean();
            string text = reader.ReadString();
            map[id] = removed ? null : text;
        }

        int graphLength = reader.ReadInt32();
        if (graphLength < 0 || graphLength != buffer.Length - buffer.Position)
        {
            throw new InvalidOperationException("The vector index payload's graph does not match its recorded length");
        }

        keys = map;
        return reader.ReadBytes(graphLength);
    }
}
