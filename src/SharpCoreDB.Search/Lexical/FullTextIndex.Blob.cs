// <copyright file="FullTextIndex.Blob.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Search.Lexical;

/// <summary>
/// The export/import half of <see cref="FullTextIndex"/>: a deterministic, order-defined view of the
/// index that <see cref="LexicalIndexBlob"/> serializes.
/// </summary>
/// <remarks>
/// The snapshot sorts terms ordinally and postings by id, so two indexes that hold the same content
/// produce the same bytes whatever order the documents were added in — which is what makes a sealed
/// lexical component content-addressed instead of insertion-ordered.
/// </remarks>
public sealed partial class FullTextIndex
{
    /// <summary>Exports the index as an ordered, deterministic snapshot.</summary>
    internal LexicalIndexSnapshot Snapshot()
    {
        var terms = new List<LexicalTermSnapshot>(_postings.Count);
        foreach (string term in _postings.Keys.OrderBy(static key => key, StringComparer.Ordinal))
        {
            List<Posting> postings = _postings[term];
            var rows = new List<LexicalPostingSnapshot>(postings.Count);
            foreach (Posting posting in postings.OrderBy(static row => row.Id))
            {
                rows.Add(new LexicalPostingSnapshot(posting.Id, posting.Frequency, [.. posting.Positions]));
            }

            terms.Add(new LexicalTermSnapshot(term, rows));
        }

        // Documents are ordered by id, not by the order Add happened to be called in: the component is
        // content-addressed, so a rebuild of the same corpus must produce the same bytes.
        var documents = new List<(long Id, int Length)>(_ids.Count);
        foreach (long id in _ids)
        {
            documents.Add((id, _lengths[id]));
        }

        documents.Sort(static (left, right) => left.Id.CompareTo(right.Id));

        var ids = new long[documents.Count];
        var lengths = new int[documents.Count];
        for (int i = 0; i < documents.Count; i++)
        {
            ids[i] = documents[i].Id;
            lengths[i] = documents[i].Length;
        }

        return new LexicalIndexSnapshot(ids, lengths, _totalTerms, terms);
    }

    /// <summary>Rebuilds an index from a snapshot produced by <see cref="Snapshot"/>.</summary>
    internal static FullTextIndex FromSnapshot(LexicalIndexSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var index = new FullTextIndex();
        for (int i = 0; i < snapshot.Ids.Length; i++)
        {
            index._ids.Add(snapshot.Ids[i]);
            index._lengths[snapshot.Ids[i]] = snapshot.Lengths[i];
        }

        index._totalTerms = snapshot.TotalTerms;

        foreach (LexicalTermSnapshot term in snapshot.Terms)
        {
            var postings = new List<Posting>(term.Postings.Count);
            foreach (LexicalPostingSnapshot row in term.Postings)
            {
                postings.Add(new Posting(row.Id, row.Frequency, [.. row.Positions]));
            }

            index._postings[term.Term] = postings;
        }

        return index;
    }
}

/// <summary>One index's content in a fixed, serializable order.</summary>
internal sealed record LexicalIndexSnapshot(
    long[] Ids,
    int[] Lengths,
    long TotalTerms,
    IReadOnlyList<LexicalTermSnapshot> Terms);

/// <summary>One term and its postings, ordered by id.</summary>
internal sealed record LexicalTermSnapshot(string Term, IReadOnlyList<LexicalPostingSnapshot> Postings);

/// <summary>One posting: the document, its term frequency and the term's positions.</summary>
internal readonly record struct LexicalPostingSnapshot(long Id, int Frequency, IReadOnlyList<int> Positions);
