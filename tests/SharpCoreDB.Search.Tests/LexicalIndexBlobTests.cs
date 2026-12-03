// <copyright file="LexicalIndexBlobTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Cases ported from munarium-datastore lexical.rs index.bin.
// </copyright>

using System.Buffers.Binary;
using SharpCoreDB.Search.Lexical;
using Xunit;

namespace SharpCoreDB.Search.Tests;

/// <summary>
/// The serialized lexical component: one deterministic document, so the artifact layer can hash it and
/// treat it like any other sealed content, and a corrupt one is refused rather than half-read.
/// </summary>
public class LexicalIndexBlobTests
{
    [Fact]
    public void LexicalIndexBlob_RoundTripsTheIndex()
    {
        FullTextIndex original = Corpus((1, "the city and its press"), (2, "boston tea destroyed"));

        FullTextIndex reloaded = LexicalIndexBlob.Read(LexicalIndexBlob.Write(original));

        Assert.Equal(original.DocumentCount, reloaded.DocumentCount);
        Assert.Equal(original.AverageDocumentLength, reloaded.AverageDocumentLength, 6);
        Assert.Equal(
            original.Search("boston tea", 2).Select(static hit => (hit.Id, hit.Score)).ToArray(),
            reloaded.Search("boston tea", 2).Select(static hit => (hit.Id, hit.Score)).ToArray());
    }

    [Fact]
    public void LexicalIndexBlob_IsDeterministicAcrossInsertionOrders()
    {
        FullTextIndex first = Corpus((1, "the city and its press"), (2, "boston tea destroyed"), (3, "a travel narrative"));
        FullTextIndex second = Corpus((3, "a travel narrative"), (1, "the city and its press"), (2, "boston tea destroyed"));

        Assert.Equal(LexicalIndexBlob.Write(first), LexicalIndexBlob.Write(second));
    }

    [Fact]
    public void LexicalIndexBlob_RefusesATruncatedBlob()
    {
        byte[] bytes = LexicalIndexBlob.Write(Corpus((1, "boston tea")));

        Assert.Throws<InvalidDataException>(() => LexicalIndexBlob.Read(bytes[..^1]));
    }

    [Fact]
    public void LexicalIndexBlob_RefusesAForeignMagic()
    {
        byte[] bytes = LexicalIndexBlob.Write(Corpus((1, "boston tea")));
        bytes[0] = (byte)'X';

        Assert.Throws<InvalidDataException>(() => LexicalIndexBlob.Read(bytes));
    }

    [Fact]
    public void LexicalIndexBlob_RefusesANewerVersion()
    {
        byte[] bytes = LexicalIndexBlob.Write(Corpus((1, "boston tea")));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), 99);

        Assert.Throws<NotSupportedException>(() => LexicalIndexBlob.Read(bytes));
    }

    [Fact]
    public void LexicalIndexBlob_RefusesATrailingByte()
    {
        byte[] bytes = LexicalIndexBlob.Write(Corpus((1, "boston tea")));
        byte[] padded = [.. bytes, 0x00];

        Assert.Throws<InvalidDataException>(() => LexicalIndexBlob.Read(padded));
    }

    private static FullTextIndex Corpus(params (long Id, string Text)[] documents)
    {
        var index = new FullTextIndex();
        foreach ((long id, string text) in documents)
        {
            index.Add(id, text);
        }

        return index;
    }
}
