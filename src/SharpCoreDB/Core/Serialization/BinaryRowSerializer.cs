// <copyright file="BinaryRowSerializer.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Core.Serialization;

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;

/// <summary>
/// High-performance binary row serializer using custom format.
/// CRITICAL: 3x faster than JSON serialization!
/// Uses modern C# 15 patterns with Span, ArrayPool, and minimal allocations.
/// ✅ PERF: Caches column name bytes to avoid per-row Encoding.UTF8.GetBytes allocations.
/// </summary>
public static class BinaryRowSerializer
{
    private static readonly ArrayPool<byte> BufferPool = ArrayPool<byte>.Shared;

    // PERF: Thread-safe cache for column name UTF8 bytes to avoid allocation per serialize call
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> _nameCache = new();

    /// <summary>
    /// Serializes a row to binary format.
    /// Format: [ColumnCount:4][Col1NameLen:4][Col1Name][Col1Type:1][Col1Value][Col2...]
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static byte[] Serialize(Dictionary<string, object> row)
    {
        ArgumentNullException.ThrowIfNull(row);

        // Calculate required size
        int totalSize = sizeof(int); // Column count
        foreach (var (key, value) in row)
        {
            totalSize += sizeof(int); // Name length
            totalSize += Encoding.UTF8.GetByteCount(key); // Name
            totalSize += sizeof(byte); // Type marker
            totalSize += GetValueSize(value); // Value
        }

        byte[]? pooledBuffer = null;
        try
        {
            // Rent from pool for zero allocation
            pooledBuffer = BufferPool.Rent(totalSize);
            var buffer = pooledBuffer.AsSpan(0, totalSize);
            int offset = 0;

            // Write column count
            BinaryPrimitives.WriteInt32LittleEndian(buffer[offset..], row.Count);
            offset += sizeof(int);

            // Write each column
            foreach (var (key, value) in row)
            {
                // PERF: Cache column name bytes to avoid allocation per row
                var nameBytes = _nameCache.GetOrAdd(key, static k => Encoding.UTF8.GetBytes(k));
                BinaryPrimitives.WriteInt32LittleEndian(buffer[offset..], nameBytes.Length);
                offset += sizeof(int);
                nameBytes.CopyTo(buffer[offset..]);
                offset += nameBytes.Length;

                // Write type and value
                offset += WriteValue(buffer[offset..], value);
            }

            // Copy to final array
            return buffer.ToArray();
        }
        finally
        {
            if (pooledBuffer is not null)
            {
                BufferPool.Return(pooledBuffer, clearArray: false);
            }
        }
    }

    /// <summary>
    /// Deserializes binary data back to a row dictionary.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static Dictionary<string, object> Deserialize(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
            return [];

        int offset = 0;

        // Read column count
        int columnCount = BinaryPrimitives.ReadInt32LittleEndian(data[offset..]);
        offset += sizeof(int);

        var result = new Dictionary<string, object>(columnCount);

        // Read each column
        for (int i = 0; i < columnCount; i++)
        {
            // Read column name
            int nameLength = BinaryPrimitives.ReadInt32LittleEndian(data[offset..]);
            offset += sizeof(int);
            
            var name = Encoding.UTF8.GetString(data.Slice(offset, nameLength));
            offset += nameLength;

            // Read type and value
            var (value, bytesRead) = ReadValue(data[offset..]);
            offset += bytesRead;

            result[name] = value;
        }

        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetValueSize(object? value) => value switch
    {
        null => sizeof(byte),
        int => sizeof(byte) + sizeof(int),
        long => sizeof(byte) + sizeof(long),
        double => sizeof(byte) + sizeof(double),
        bool => sizeof(byte) + sizeof(bool),
        DateTime => sizeof(byte) + sizeof(long), // Binary format (9 bytes total)
        string s => sizeof(byte) + sizeof(int) + Encoding.UTF8.GetByteCount(s),
        byte[] b => sizeof(byte) + sizeof(int) + b.Length,
        _ => sizeof(byte) + sizeof(int) + Encoding.UTF8.GetByteCount(value.ToString() ?? string.Empty)
    };

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int WriteValue(Span<byte> buffer, object? value)
    {
        int offset = 0;

        switch (value)
        {
            case null:
                buffer[offset++] = 0; // Type: Null
                break;

            case int i:
                buffer[offset++] = 1; // Type: Int32
                BinaryPrimitives.WriteInt32LittleEndian(buffer[offset..], i);
                offset += sizeof(int);
                break;

            case long l:
                buffer[offset++] = 2; // Type: Int64
                BinaryPrimitives.WriteInt64LittleEndian(buffer[offset..], l);
                offset += sizeof(long);
                break;

            case double d:
                buffer[offset++] = 3; // Type: Double
                BinaryPrimitives.WriteDoubleLittleEndian(buffer[offset..], d);
                offset += sizeof(double);
                break;

            case bool b:
                buffer[offset++] = 4; // Type: Boolean
                buffer[offset++] = b ? (byte)1 : (byte)0;
                break;

            case DateTime dt:
                buffer[offset++] = 5; // Type: DateTime
                // ✅ EFFICIENT BINARY: Use ToBinary() format instead of ISO8601
                DateTime utcDateTime;
                if (dt.Kind == DateTimeKind.Utc)
                {
                    utcDateTime = dt;
                }
                else if (dt.Kind == DateTimeKind.Local)
                {
                    utcDateTime = dt.ToUniversalTime();
                }
                else
                {
                    utcDateTime = DateTime.SpecifyKind(dt, DateTimeKind.Utc);
                }
                BinaryPrimitives.WriteInt64LittleEndian(buffer[offset..], utcDateTime.ToBinary());
                offset += sizeof(long);
                break;

            case string s:
                buffer[offset++] = 6; // Type: String
                int stringByteCount = Encoding.UTF8.GetByteCount(s);
                BinaryPrimitives.WriteInt32LittleEndian(buffer[offset..], stringByteCount);
                offset += sizeof(int);
                Encoding.UTF8.GetBytes(s, buffer.Slice(offset, stringByteCount));
                offset += stringByteCount;
                break;

            case byte[] bytes:
                buffer[offset++] = 7; // Type: ByteArray
                BinaryPrimitives.WriteInt32LittleEndian(buffer[offset..], bytes.Length);
                offset += sizeof(int);
                bytes.CopyTo(buffer[offset..]);
                offset += bytes.Length;
                break;

            default:
                // Fallback to string
                buffer[offset++] = 6; // Type: String
                var fallbackBytes = Encoding.UTF8.GetBytes(value.ToString() ?? string.Empty);
                BinaryPrimitives.WriteInt32LittleEndian(buffer[offset..], fallbackBytes.Length);
                offset += sizeof(int);
                fallbackBytes.CopyTo(buffer[offset..]);
                offset += fallbackBytes.Length;
                break;
        }

        return offset;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static (object value, int bytesRead) ReadValue(ReadOnlySpan<byte> buffer)
    {
        int offset = 0;
        byte typeMarker = buffer[offset++];

        return typeMarker switch
        {
            0 => (null, sizeof(byte)),
            1 => (BinaryPrimitives.ReadInt32LittleEndian(buffer[offset..]), sizeof(byte) + sizeof(int)),
            2 => (BinaryPrimitives.ReadInt64LittleEndian(buffer[offset..]), sizeof(byte) + sizeof(long)),
            3 => (BinaryPrimitives.ReadDoubleLittleEndian(buffer[offset..]), sizeof(byte) + sizeof(double)),
            4 => (buffer[offset] == 1, sizeof(byte) + sizeof(bool)),
            5 => ReadDateTime(buffer[offset..]),
            6 => ReadString(buffer[offset..]),
            7 => ReadByteArray(buffer[offset..]),
            _ => throw new InvalidOperationException($"Unknown type marker: {typeMarker}")
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (string value, int bytesRead) ReadString(ReadOnlySpan<byte> buffer)
    {
        int length = BinaryPrimitives.ReadInt32LittleEndian(buffer);
        var value = Encoding.UTF8.GetString(buffer.Slice(sizeof(int), length));

        // The caller advances by this count, so it has to include the type marker — the other markers do, and leaving
        // it out shifted every later column by one byte per string (issue #630).
        return (value, sizeof(byte) + sizeof(int) + length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (byte[] value, int bytesRead) ReadByteArray(ReadOnlySpan<byte> buffer)
    {
        int length = BinaryPrimitives.ReadInt32LittleEndian(buffer);
        var value = buffer.Slice(sizeof(int), length).ToArray();
        return (value, sizeof(byte) + sizeof(int) + length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (DateTime value, int bytesRead) ReadDateTime(ReadOnlySpan<byte> buffer)
    {
        long binaryValue = BinaryPrimitives.ReadInt64LittleEndian(buffer);
        return (DateTime.FromBinary(binaryValue), sizeof(byte) + sizeof(long));
    }
}
