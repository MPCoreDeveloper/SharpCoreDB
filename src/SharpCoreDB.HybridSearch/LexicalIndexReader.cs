// <copyright file="LexicalIndexReader.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.HybridSearch;

using SharpCoreDB.Search.Lexical;
using SharpCoreDB.VectorSearch.Artifacts;

/// <summary>
/// The adapter that makes a sealed lexical component searchable: it decodes the bytes with
/// <see cref="LexicalIndexBlob"/> and exposes them through the artifact layer's
/// <see cref="ILexicalComponentReader"/>.
/// </summary>
/// <remarks>
/// This type lives in the hybrid package on purpose. The artifact layer must not depend on the lexical
/// one (and does not reference it); the hybrid package references both and is therefore the only place
/// that can bridge them. Pass <see cref="FromBytes"/> to
/// <c>OpenShard.Open(..., lexicalFactory: LexicalIndexReader.FromBytes)</c>.
/// </remarks>
public sealed class LexicalIndexReader : ILexicalComponentReader
{
    private readonly FullTextIndex _index;

    private LexicalIndexReader(FullTextIndex index) => _index = index;

    /// <inheritdoc />
    public int DocumentCount => _index.DocumentCount;

    /// <summary>Decode a sealed lexical component.</summary>
    /// <param name="blob">The component bytes.</param>
    /// <exception cref="InvalidDataException">The bytes are not a lexical component.</exception>
    /// <exception cref="NotSupportedException">The component version is newer than this reader.</exception>
    public static LexicalIndexReader FromBytes(byte[] blob)
    {
        ArgumentNullException.ThrowIfNull(blob);
        return new LexicalIndexReader(LexicalIndexBlob.Read(blob));
    }

    /// <inheritdoc />
    public IReadOnlyList<LexicalCandidate> Search(string query, int k)
    {
        IReadOnlyList<LexicalHit> hits = _index.Search(query, k);
        var candidates = new List<LexicalCandidate>(hits.Count);
        foreach (LexicalHit hit in hits)
        {
            candidates.Add(new LexicalCandidate(hit.Id, hit.Score));
        }

        return candidates;
    }
}
