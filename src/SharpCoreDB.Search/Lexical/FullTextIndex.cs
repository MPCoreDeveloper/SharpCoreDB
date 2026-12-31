// <copyright file="FullTextIndex.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore lexical.rs (BM25 over Tantivy).
// </copyright>

namespace SharpCoreDB.Search.Lexical;

using SharpCoreDB.Diagnostics;

/// <summary>
/// An in-memory full-text index: an inverted index with positions, scored with Okapi BM25.
/// </summary>
/// <remarks>
/// Documents are indexed through <see cref="LexicalAnalyzer"/>, so queries and documents share one
/// definition of a term. A query whose analyzed terms contain an adjacent pair (a phrase) gets a
/// bounded boost — positions are stored precisely so that rule is possible.
/// </remarks>
public sealed partial class FullTextIndex
{
    /// <summary>BM25 term-frequency saturation.</summary>
    public const double K1 = 1.2;

    /// <summary>BM25 length-normalization.</summary>
    public const double B = 0.75;

    /// <summary>The multiplicative phrase bonus applied when every adjacent query pair is present.</summary>
    public const double PhraseBoost = 1.5;

    private readonly Dictionary<string, List<Posting>> _postings = new(StringComparer.Ordinal);
    private readonly Dictionary<long, int> _lengths = new();
    private readonly List<long> _ids = new();
    private long _totalTerms;

    /// <summary>Gets the number of indexed documents.</summary>
    public int DocumentCount => _ids.Count;

    /// <summary>Gets the average analyzed document length.</summary>
    public double AverageDocumentLength => _ids.Count == 0 ? 0.0 : (double)_totalTerms / _ids.Count;

    /// <summary>Index one document.</summary>
    /// <param name="id">The document (row) id.</param>
    /// <param name="text">The document text.</param>
    public void Add(long id, string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        IReadOnlyList<(string Term, int Position)> analyzed = LexicalAnalyzer.Analyze(text);
        if (_lengths.TryGetValue(id, out int previousLength))
        {
            _totalTerms -= previousLength;
            RemovePostings(id);
        }
        else
        {
            _ids.Add(id);
        }

        _lengths[id] = analyzed.Count;
        _totalTerms += analyzed.Count;

        var positionsByTerm = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        foreach ((string term, int position) in analyzed)
        {
            if (!positionsByTerm.TryGetValue(term, out List<int>? positions))
            {
                positions = [];
                positionsByTerm[term] = positions;
            }

            positions.Add(position);
        }

        foreach ((string term, List<int> positions) in positionsByTerm)
        {
            if (!_postings.TryGetValue(term, out List<Posting>? postings))
            {
                postings = [];
                _postings[term] = postings;
            }

            postings.Add(new Posting(id, positions.Count, positions));
        }
    }

    private void RemovePostings(long id)
    {
        List<string>? emptyTerms = null;
        foreach ((string term, List<Posting> postings) in _postings)
        {
            postings.RemoveAll(posting => posting.Id == id);
            if (postings.Count == 0)
            {
                (emptyTerms ??= []).Add(term);
            }
        }

        if (emptyTerms is not null)
        {
            foreach (string term in emptyTerms)
            {
                _postings.Remove(term);
            }
        }
    }

    /// <summary>
    /// Score the index for a query and return the best <paramref name="k"/> hits (higher score first,
    /// ties broken by id so results are reproducible).
    /// </summary>
    public IReadOnlyList<LexicalHit> Search(string query, int k) => Search(LexicalPlan.FromQuery(query), k);

    /// <summary>Score the index for a plan and return the best <paramref name="k"/> hits.</summary>
    public IReadOnlyList<LexicalHit> Search(LexicalPlan plan, int k) => SearchDiagnosed(plan, k).Candidates;

    /// <summary>Score the index for a plain query, with the diagnostics that explain the list.</summary>
    public CandidateBatch<LexicalHit> SearchDiagnosed(string query, int k)
        => SearchDiagnosed(LexicalPlan.FromQuery(query), k);

    /// <summary>
    /// Score the index for a plan. The plan's terms are already analyzed, so nothing is re-derived here;
    /// a plan produced by a different analyzer contract is refused rather than reinterpreted.
    /// </summary>
    /// <param name="plan">The analyzed query.</param>
    /// <param name="k">Maximum number of hits.</param>
    /// <exception cref="NotSupportedException">The plan was analyzed by a different contract.</exception>
    /// <exception cref="ArgumentException">The plan is malformed.</exception>
    public CandidateBatch<LexicalHit> SearchDiagnosed(LexicalPlan plan, int k)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(k);
        plan.Validate();

        if (!string.Equals(plan.AnalyzerContract, LexicalAnalyzer.ContractVersion, StringComparison.Ordinal))
        {
            throw new NotSupportedException(
                $"the plan was analyzed by '{plan.AnalyzerContract}', this index by " +
                $"'{LexicalAnalyzer.ContractVersion}'; the terms mean different things, so the plan is " +
                "refused rather than reinterpreted");
        }

        double averageLength = AverageDocumentLength;
        if (_ids.Count == 0 || plan.Terms.Count == 0 || averageLength <= 0.0)
        {
            return EmptyBatch(plan, k);
        }

        int documents = _ids.Count;
        var scores = new Dictionary<long, double>();
        var matchedTerms = new Dictionary<long, int>();
        var scoredTerms = new HashSet<string>(StringComparer.Ordinal);

        foreach (string text in plan.Terms.Select(planTerm => planTerm.Text))
        {
            // A plan may repeat a term; scoring it twice would double-weight the query by accident.
            if (!scoredTerms.Add(text))
            {
                continue;
            }

            if (!_postings.TryGetValue(text, out List<Posting>? postings) || postings.Count == 0)
            {
                continue;
            }

            // BM25 idf in its standard +0.5 smoothed form.
            double documentFrequency = postings.Count;
            double idf = Math.Log(1.0 + ((documents - documentFrequency + 0.5) / (documentFrequency + 0.5)));

            foreach (Posting posting in postings)
            {
                double tf = posting.Frequency;
                double length = _lengths[posting.Id];
                double denominator = tf + (K1 * (1.0 - B + (B * length / averageLength)));
                double contribution = idf * (tf * (K1 + 1.0) / denominator);
                scores[posting.Id] = scores.TryGetValue(posting.Id, out double existing)
                    ? existing + contribution
                    : contribution;

                // One posting per (term, document), so this counts the distinct planned terms matched.
                matchedTerms[posting.Id] = matchedTerms.TryGetValue(posting.Id, out int seen) ? seen + 1 : 1;
            }
        }

        int matched = scores.Count;
        if (matched == 0)
        {
            return EmptyBatch(plan, k);
        }

        var phrasePairs = new List<(string First, string Second)>();
        foreach (IReadOnlyList<PlanTerm> group in plan.Phrases)
        {
            for (int i = 0; i + 1 < group.Count; i++)
            {
                phrasePairs.Add((group[i].Text, group[i + 1].Text));
            }
        }

        if (phrasePairs.Count > 0)
        {
            foreach (long id in scores.Keys
                         .Where(id => ContainsEveryPhrase(id, phrasePairs))
                         .ToList())
            {
                scores[id] *= PhraseBoost;
            }
        }

        // A demotion keeps a document eligible and only lowers its score, so a demoted term cannot be
        // used to hide a document — that is a filter's job, and the plan has one for it.
        foreach (PlanDemotion demotion in plan.Demotions)
        {
            if (!_postings.TryGetValue(demotion.Contains, out List<Posting>? postings))
            {
                continue;
            }

            foreach (long id in postings.Select(posting => posting.Id))
            {
                if (scores.TryGetValue(id, out double score))
                {
                    scores[id] = score * demotion.Multiplier;
                }
            }
        }

        bool minimumShouldMatchRemoved = false;
        if (plan.MinimumShouldMatch > 0)
        {
            foreach (long id in scores.Keys.ToList())
            {
                int matchedCount = matchedTerms.TryGetValue(id, out int count) ? count : 0;
                if (matchedCount < plan.MinimumShouldMatch)
                {
                    scores.Remove(id);
                    minimumShouldMatchRemoved = true;
                }
            }
        }

        var hits = new List<LexicalHit>(scores.Count);
        foreach ((long id, double score) in scores)
        {
            hits.Add(new LexicalHit(id, (float)score));
        }

        hits.Sort(static (a, b) =>
        {
            int byScore = b.Score.CompareTo(a.Score);
            return byScore != 0 ? byScore : a.Id.CompareTo(b.Id);
        });

        List<LexicalHit> page = hits.Take(k).ToList();
        string? reason;
        if (minimumShouldMatchRemoved)
        {
            reason = "below_minimum_should_match";
        }
        else if (hits.Count > page.Count)
        {
            reason = "rank_cutoff";
        }
        else
        {
            reason = null;
        }

        return new CandidateBatch<LexicalHit>(
            page,
            new CandidateDiagnostics
            {
                Requested = k,
                CandidateLimit = k,
                Fetched = matched,
                Accepted = page.Count,
                Rejected = matched - page.Count,
                RejectionReason = reason,
                Terms = scoredTerms.Count,
                Exhausted = hits.Count <= k,
            });
    }

    private static CandidateBatch<LexicalHit> EmptyBatch(LexicalPlan plan, int k) => new(
        [],
        new CandidateDiagnostics
        {
            Requested = k,
            CandidateLimit = k,
            Fetched = 0,
            Accepted = 0,
            Rejected = 0,
            Terms = plan.Terms.Count,
            Exhausted = true,
        });

    private bool ContainsEveryPhrase(long id, IReadOnlyList<(string First, string Second)> phrases)
    {
        foreach ((string first, string second) in phrases)
        {
            if (!HasAdjacent(id, first, second))
            {
                return false;
            }
        }

        return true;
    }

    private bool HasAdjacent(long id, string first, string second)
    {
        List<int>? firstPositions = PositionsOf(first, id);
        List<int>? secondPositions = PositionsOf(second, id);
        if (firstPositions is null || secondPositions is null)
        {
            return false;
        }

        return firstPositions.Any(position => secondPositions.Contains(position + 1));
    }

    private List<int>? PositionsOf(string term, long id)
    {
        if (!_postings.TryGetValue(term, out List<Posting>? postings))
        {
            return null;
        }

        foreach (Posting posting in postings)
        {
            if (posting.Id == id)
            {
                return posting.Positions;
            }
        }

        return null;
    }

    private sealed record Posting(long Id, int Frequency, List<int> Positions);
}
