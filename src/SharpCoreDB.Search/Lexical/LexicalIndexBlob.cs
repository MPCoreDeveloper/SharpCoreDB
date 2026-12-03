// <copyright file="LexicalIndexBlob.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore lexical.rs index.bin.
// </copyright>

namespace SharpCoreDB.Search.Lexical;

using System.Buffers.Binary;
using System.Text;
using SharpCoreDB.Serialization;

/// <summary>
/// The serialized lexical component (<c>lexical/index.bin</c>): postings, positions, document lengths
/// and the total term count, in one deterministic document.
/// </summary>
/// <remarks>
/// <para>
/// Layout, all little-endian: <c>[magic:8 "SCDBLEX1"][version:u32][totalTerms:i64][documents:i64]</c>,
/// then per document <c>[id:i64][length:i32]</c> in index order, then <c>[termCount:i64]</c>, then per
/// term (ordinal order) <c>[byteLength:i32][utf8][postingCount:i32]</c> and per posting (id order)
/// <c>[id:i64][frequency:i32][positionCount:i32][position:i32…]</c>.
/// </para>
/// <para>
/// Determinism is the point: terms are sorted and postings are sorted, so two builds of the same
/// content produce the same bytes — which is what lets the artifact layer hash this component and treat
/// it like any other sealed content.
/// </para>
/// </remarks>
public static class LexicalIndexBlob
{
    /// <summary>The component's magic bytes.</summary>
    public static ReadOnlySpan<byte> Magic => "SCDBLEX1"u8;

    /// <summary>The component format version this reader understands.</summary>
    public const int Version = 1;

    /// <summary>Header size: 8 (magic) + 4 (version) + 8 (totalTerms) + 8 (documents).</summary>
    public const int HeaderSize = 8 + sizeof(uint) + sizeof(long) + sizeof(long);

    /// <summary>Serialize an index.</summary>
    /// <param name="index">The index to serialize.</param>
    /// <exception cref="ArgumentNullException">The index is null.</exception>
    public static byte[] Write(FullTextIndex index)
    {
        ArgumentNullException.ThrowIfNull(index);

        using var stream = new MemoryStream();
        stream.Write(Magic);
        WriteU32(stream, Version);

        LexicalIndexSnapshot snapshot = index.Snapshot();
        WriteI64(stream, snapshot.TotalTerms);
        WriteI64(stream, snapshot.Ids.Length);

        for (int i = 0; i < snapshot.Ids.Length; i++)
        {
            WriteI64(stream, snapshot.Ids[i]);
            WriteI32(stream, snapshot.Lengths[i]);
        }

        WriteI64(stream, snapshot.Terms.Count);
        foreach (LexicalTermSnapshot term in snapshot.Terms)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(term.Term);
            WriteI32(stream, utf8.Length);
            stream.Write(utf8);
            WriteI32(stream, term.Postings.Count);

            foreach (LexicalPostingSnapshot posting in term.Postings)
            {
                WriteI64(stream, posting.Id);
                WriteI32(stream, posting.Frequency);
                WriteI32(stream, posting.Positions.Count);
                foreach (int position in posting.Positions)
                {
                    WriteI32(stream, position);
                }
            }
        }

        return stream.ToArray();
    }

    private static void WriteU32(Stream stream, uint value)
    {
        Span<byte> buffer = stackalloc byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, value);
        stream.Write(buffer);
    }

    private static void WriteI32(Stream stream, int value)
    {
        Span<byte> buffer = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, value);
        stream.Write(buffer);
    }

    private static void WriteI64(Stream stream, long value)
    {
        Span<byte> buffer = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(buffer, value);
        stream.Write(buffer);
    }

    /// <summary>
    /// Read an index back. Every declared count and length is bounded against the remaining bytes, so a
    /// corrupt or hostile blob is refused instead of allocating.
    /// </summary>
    /// <param name="bytes">The component bytes.</param>
    /// <exception cref="InvalidDataException">The blob is not a lexical component or is corrupt.</exception>
    /// <exception cref="NotSupportedException">The blob's format version is newer than this reader.</exception>
    public static FullTextIndex Read(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < HeaderSize)
        {
            throw new InvalidDataException(
                $"lexical component is {bytes.Length} bytes, shorter than its {HeaderSize}-byte header");
        }

        if (!bytes[..Magic.Length].SequenceEqual(Magic))
        {
            throw new InvalidDataException("lexical component has the wrong magic");
        }

        uint version = CheckedBytes.LeU32At(bytes, 8, "lexical component version");
        if (version != Version)
        {
            throw new NotSupportedException(
                $"lexical component version {version} is not the {Version} this reader understands");
        }

        long totalTerms = CheckedBytes.LeI64At(bytes, 12, "lexical component total terms");
        long documentCount = CheckedBytes.LeI64At(bytes, 20, "lexical component document count");
        if (totalTerms < 0 || documentCount < 0)
        {
            throw new InvalidDataException(
                $"lexical component declares {documentCount} documents and {totalTerms} terms");
        }

        long documentBytes = CheckedBytes.CheckedSize(
            documentCount,
            sizeof(long) + sizeof(int),
            "lexical component documents");
        if (documentBytes > bytes.Length - HeaderSize)
        {
            throw new InvalidDataException(
                $"lexical component declares {documentCount} documents, more than its {bytes.Length} bytes hold");
        }

        long cursor = HeaderSize;
        var ids = new long[documentCount];
        var lengths = new int[documentCount];
        for (int i = 0; i < ids.Length; i++)
        {
            ids[i] = CheckedBytes.LeI64At(bytes, cursor, $"lexical component document {i} id");
            cursor += sizeof(long);
            lengths[i] = CheckedBytes.LeI32At(bytes, cursor, $"lexical component document {i} length");
            cursor += sizeof(int);

            if (lengths[i] < 0)
            {
                throw new InvalidDataException(
                    $"lexical component document {ids[i]} declares {lengths[i]} terms");
            }
        }

        long termCount = CheckedBytes.LeI64At(bytes, cursor, "lexical component term count");
        cursor += sizeof(long);

        // Every term costs at least its length prefix and posting count, so the remaining bytes bound it.
        if (termCount < 0 || termCount > (bytes.Length - cursor) / (sizeof(int) + sizeof(int)))
        {
            throw new InvalidDataException(
                $"lexical component declares {termCount} terms, more than its remaining bytes allow");
        }

        var terms = new List<LexicalTermSnapshot>((int)termCount);
        for (long t = 0; t < termCount; t++)
        {
            (LexicalTermSnapshot term, long next) = ReadTerm(bytes, cursor, t);
            terms.Add(term);
            cursor = next;
        }

        if (cursor != bytes.Length)
        {
            throw new InvalidDataException(
                $"lexical component has {bytes.Length - cursor} trailing bytes after its last term");
        }

        return FullTextIndex.FromSnapshot(new LexicalIndexSnapshot(ids, lengths, totalTerms, terms));
    }

    private static (LexicalTermSnapshot Term, long Next) ReadTerm(ReadOnlySpan<byte> bytes, long cursor, long index)
    {
        int byteLength = CheckedBytes.LeI32At(bytes, cursor, $"lexical component term {index} byte length");
        cursor += sizeof(int);
        if (byteLength <= 0)
        {
            throw new InvalidDataException($"lexical component term {index} declares {byteLength} bytes");
        }

        string term = Encoding.UTF8.GetString(
            CheckedBytes.SliceAt(bytes, cursor, byteLength, $"lexical component term {index}"));
        cursor += byteLength;

        int postingCount = CheckedBytes.LeI32At(bytes, cursor, $"lexical component term {index} posting count");
        cursor += sizeof(int);

        long postingSize = sizeof(long) + sizeof(int) + sizeof(int);
        if (postingCount < 0 || postingCount > (bytes.Length - cursor) / postingSize)
        {
            throw new InvalidDataException(
                $"lexical component term {index} declares {postingCount} postings, more than its remaining bytes allow");
        }

        var postings = new List<LexicalPostingSnapshot>(postingCount);
        for (int p = 0; p < postingCount; p++)
        {
            long id = CheckedBytes.LeI64At(bytes, cursor, $"lexical component term {index} posting {p} id");
            cursor += sizeof(long);
            int frequency = CheckedBytes.LeI32At(bytes, cursor, $"lexical component term {index} posting {p} frequency");
            cursor += sizeof(int);
            int positionCount = CheckedBytes.LeI32At(bytes, cursor, $"lexical component term {index} posting {p} positions");
            cursor += sizeof(int);

            if (frequency <= 0)
            {
                throw new InvalidDataException(
                    $"lexical component term {index} posting {p} declares frequency {frequency}");
            }

            if (positionCount <= 0 || positionCount > (bytes.Length - cursor) / sizeof(int))
            {
                throw new InvalidDataException(
                    $"lexical component term {index} posting {p} declares {positionCount} positions, more than its remaining bytes allow");
            }

            var positions = new int[positionCount];
            for (int i = 0; i < positions.Length; i++)
            {
                positions[i] = CheckedBytes.LeI32At(bytes, cursor, $"lexical component term {index} posting {p} position {i}");
                cursor += sizeof(int);

                if (positions[i] < 0)
                {
                    throw new InvalidDataException(
                        $"lexical component term {index} posting {p} holds position {positions[i]}");
                }
            }

            postings.Add(new LexicalPostingSnapshot(id, frequency, positions));
        }

        return (new LexicalTermSnapshot(term, postings), cursor);
    }
}
