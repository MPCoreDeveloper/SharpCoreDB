// <copyright file="LexicalPlanTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Cases ported from munarium-datastore lexical.rs LexicalPlan.
// </copyright>

using SharpCoreDB.Diagnostics;
using SharpCoreDB.Search.Lexical;
using Xunit;

namespace SharpCoreDB.Search.Tests;

/// <summary>
/// M3 — the query as a plan: analyzed terms, phrase groups, demotions, a minimum-should-match and the
/// analyzer contract that produced them. The string API stays exactly as it was, expressed through the
/// plan so there is one scoring implementation.
/// </summary>
public class LexicalPlanTests
{
    private static FullTextIndex Corpus()
    {
        var index = new FullTextIndex();
        index.Add(1, "the city and its press, described at length");
        index.Add(2, "boston tea was destroyed in the harbour");
        index.Add(3, "a boston travel narrative");
        return index;
    }

    [Fact]
    public void FromQuery_KeepsDistinctTermsAndOneGroupPerAdjacentPair()
    {
        LexicalPlan plan = LexicalPlan.FromQuery("boston tea boston");

        Assert.Equal(["boston", "tea"], plan.Terms.Select(static term => term.Text).ToArray());
        Assert.Equal(2, plan.Phrases.Count);
        Assert.Equal(LexicalAnalyzer.ContractVersion, plan.AnalyzerContract);
    }

    [Fact]
    public void Search_WithAPlan_MatchesTheStringApi()
    {
        FullTextIndex index = Corpus();

        IReadOnlyList<LexicalHit> byString = index.Search("boston tea", 3);
        IReadOnlyList<LexicalHit> byPlan = index.Search(LexicalPlan.FromQuery("boston tea"), 3);

        Assert.Equal(
            byString.Select(static hit => hit.Id).ToArray(),
            byPlan.Select(static hit => hit.Id).ToArray());
        Assert.Equal(byString[0].Score, byPlan[0].Score);
    }

    [Fact]
    public void SearchDiagnosed_ReportsFetchedAcceptedAndWhyTheListWasCut()
    {
        FullTextIndex index = Corpus();

        CandidateBatch<LexicalHit> batch = index.SearchDiagnosed("boston", 1);

        Assert.Equal(2, batch.Diagnostics.Fetched);
        Assert.Equal(1, batch.Diagnostics.Accepted);
        Assert.Equal(1, batch.Diagnostics.Rejected);
        Assert.Equal("rank_cutoff", batch.Diagnostics.RejectionReason);
        Assert.Equal(1, batch.Diagnostics.Terms);
        Assert.False(batch.Diagnostics.Exhausted);
    }

    [Fact]
    public void APlanFromAnotherAnalyzer_IsRefused()
    {
        FullTextIndex index = Corpus();
        LexicalPlan foreign = LexicalPlan.FromQuery("boston") with { AnalyzerContract = "munarium-en@1" };

        Assert.Throws<NotSupportedException>(() => index.Search(foreign, 3));
    }

    [Fact]
    public void ADemotion_LowersADocumentWithoutRemovingIt()
    {
        FullTextIndex index = Corpus();
        IReadOnlyList<LexicalHit> plain = index.Search("boston", 3);
        LexicalPlan demoted = LexicalPlan.FromQuery("boston") with
        {
            Demotions = [new PlanDemotion { Contains = "travel", Multiplier = 0.25 }],
        };

        IReadOnlyList<LexicalHit> hits = index.Search(demoted, 3);

        Assert.Equal(plain.Count, hits.Count);
        float before = plain.Single(static hit => hit.Id == 3).Score;
        float after = hits.Single(static hit => hit.Id == 3).Score;
        Assert.True(after < before, $"the demotion must lower the score ({after} should be below {before})");
    }

    [Fact]
    public void MinimumShouldMatch_RemovesDocumentsBelowIt_AndSaysSo()
    {
        FullTextIndex index = Corpus();
        LexicalPlan plan = LexicalPlan.FromQuery("boston tea") with { MinimumShouldMatch = 2 };

        CandidateBatch<LexicalHit> batch = index.SearchDiagnosed(plan, 3);

        Assert.Single(batch.Candidates);
        Assert.Equal(2, batch.Candidates[0].Id);
        Assert.Equal("below_minimum_should_match", batch.Diagnostics.RejectionReason);
    }

    [Fact]
    public void AnExpandedTerm_IsInformationalAndDoesNotChangeTheRanking()
    {
        FullTextIndex index = Corpus();
        LexicalPlan plain = LexicalPlan.FromQuery("boston");
        LexicalPlan expanded = plain with
        {
            Terms = [new PlanTerm { Text = "boston", Expanded = true }],
        };

        Assert.Equal(
            index.Search(plain, 3).Select(static hit => hit.Id).ToArray(),
            index.Search(expanded, 3).Select(static hit => hit.Id).ToArray());
        Assert.Equal(index.Search(plain, 3)[0].Score, index.Search(expanded, 3)[0].Score);
    }

    [Fact]
    public void Validate_RefusesADemotionAboveOne()
    {
        var plan = new LexicalPlan
        {
            Terms = [new PlanTerm { Text = "boston" }],
            Demotions = [new PlanDemotion { Contains = "boston", Multiplier = 1.5 }],
        };

        Assert.Throws<ArgumentException>(plan.Validate);
    }

    [Fact]
    public void Validate_RefusesAMinimumShouldMatchBeyondTheTerms()
    {
        var plan = new LexicalPlan
        {
            Terms = [new PlanTerm { Text = "boston" }],
            MinimumShouldMatch = 2,
        };

        Assert.Throws<ArgumentException>(plan.Validate);
    }
}
