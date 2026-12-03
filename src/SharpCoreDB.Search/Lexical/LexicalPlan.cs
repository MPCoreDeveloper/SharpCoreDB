// <copyright file="LexicalPlan.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore lexical.rs LexicalPlan.
// </copyright>

namespace SharpCoreDB.Search.Lexical;

/// <summary>One planned term, and whether an expansion rule or model added it.</summary>
public sealed record PlanTerm
{
    /// <summary>Gets the analyzed term text (already folded and stemmed).</summary>
    public string Text { get; init; } = string.Empty;

    /// <summary>
    /// Gets whether the term came from an expansion rather than the query text. Informational: it is
    /// carried so a caller can explain a hit, and it deliberately does <b>not</b> change the weight — a
    /// hidden multiplier on expanded terms is exactly the kind of silent difference a plan exists to
    /// rule out.
    /// </summary>
    public bool Expanded { get; init; }
}

/// <summary>A score multiplier applied to documents that contain a given term.</summary>
public sealed record PlanDemotion
{
    /// <summary>Gets the analyzed term whose presence demotes a document.</summary>
    public string Contains { get; init; } = string.Empty;

    /// <summary>Gets the multiplier (0 &lt; multiplier &lt;= 1).</summary>
    public double Multiplier { get; init; } = 1.0;
}

/// <summary>
/// A lexical query as a <b>plan</b>: analyzed terms, phrase groups, demotions, a minimum-should-match
/// and the analyzer contract that produced the terms.
/// </summary>
/// <remarks>
/// <para>
/// The difference between a plan and a string is where the meaning lives. With a string, every backend
/// re-derives tokenization, folding and stemming, so two engines that disagree are indistinguishable
/// from two engines that were asked different questions. A plan carries the analyzed terms and the
/// contract that produced them, so a mismatch is a refusal rather than a different answer.
/// </para>
/// <para>
/// <see cref="FromQuery"/> turns a plain query into a plan with exactly the semantics the string API
/// always had: distinct terms plus an adjacency requirement for every adjacent pair.
/// </para>
/// </remarks>
public sealed record LexicalPlan
{
    /// <summary>Gets the analyzer contract the terms were produced by.</summary>
    public string AnalyzerContract { get; init; } = LexicalAnalyzer.ContractVersion;

    /// <summary>Gets the planned terms (distinct; order is preserved for diagnostics).</summary>
    public IReadOnlyList<PlanTerm> Terms { get; init; } = [];

    /// <summary>
    /// Gets the phrase groups. Every group of two or more terms requires its terms to be adjacent, in
    /// order, in the document.
    /// </summary>
    public IReadOnlyList<IReadOnlyList<PlanTerm>> Phrases { get; init; } = [];

    /// <summary>Gets the demotions applied to the score of documents that contain a term.</summary>
    public IReadOnlyList<PlanDemotion> Demotions { get; init; } = [];

    /// <summary>
    /// Gets how many distinct planned terms a document must match to be eligible. 0 means "any single
    /// term is enough".
    /// </summary>
    public int MinimumShouldMatch { get; init; }

    /// <summary>
    /// Build a plan from a plain query: distinct analyzed terms plus one adjacency group per adjacent
    /// pair — the behaviour the string API has always had, expressed as data.
    /// </summary>
    /// <param name="query">The raw query text.</param>
    /// <exception cref="ArgumentNullException">The query is null.</exception>
    public static LexicalPlan FromQuery(string query)
    {
        ArgumentNullException.ThrowIfNull(query);

        IReadOnlyList<(string Term, int Position)> analyzed = LexicalAnalyzer.Analyze(query);

        var terms = new List<PlanTerm>(analyzed.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach ((string term, _) in analyzed)
        {
            if (seen.Add(term))
            {
                terms.Add(new PlanTerm { Text = term });
            }
        }

        var phrases = new List<IReadOnlyList<PlanTerm>>();
        for (int i = 0; i + 1 < analyzed.Count; i++)
        {
            if (analyzed[i + 1].Position == analyzed[i].Position + 1)
            {
                phrases.Add([new PlanTerm { Text = analyzed[i].Term }, new PlanTerm { Text = analyzed[i + 1].Term }]);
            }
        }

        return new LexicalPlan { Terms = terms, Phrases = phrases };
    }

    /// <summary>Validates the plan before it is executed or sealed.</summary>
    /// <exception cref="ArgumentException">A term, phrase group, demotion or bound is unusable.</exception>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(AnalyzerContract))
        {
            throw new ArgumentException("a lexical plan needs an analyzer contract", nameof(AnalyzerContract));
        }

        foreach (PlanTerm term in Terms)
        {
            if (string.IsNullOrWhiteSpace(term.Text))
            {
                throw new ArgumentException("a lexical plan holds an empty term", nameof(Terms));
            }
        }

        foreach (IReadOnlyList<PlanTerm> group in Phrases)
        {
            if (group.Count < 2)
            {
                throw new ArgumentException("a phrase group needs at least two terms", nameof(Phrases));
            }

            foreach (PlanTerm term in group)
            {
                if (string.IsNullOrWhiteSpace(term.Text))
                {
                    throw new ArgumentException("a phrase group holds an empty term", nameof(Phrases));
                }
            }
        }

        foreach (PlanDemotion demotion in Demotions)
        {
            if (string.IsNullOrWhiteSpace(demotion.Contains))
            {
                throw new ArgumentException("a demotion needs a term to match", nameof(Demotions));
            }

            if (!double.IsFinite(demotion.Multiplier) || demotion.Multiplier <= 0.0 || demotion.Multiplier > 1.0)
            {
                throw new ArgumentException(
                    $"a demotion multiplier must be within (0, 1] (got {demotion.Multiplier}); " +
                    "a value above 1 would silently promote",
                    nameof(Demotions));
            }
        }

        if (MinimumShouldMatch < 0 || MinimumShouldMatch > Terms.Count)
        {
            throw new ArgumentException(
                $"MinimumShouldMatch {MinimumShouldMatch} is outside 0..{Terms.Count}",
                nameof(MinimumShouldMatch));
        }
    }
}
