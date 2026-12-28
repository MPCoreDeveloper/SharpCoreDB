// <copyright file="DiskAnnContractTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>
namespace SharpCoreDB.VectorSearch.Tests;

using SharpCoreDB.Diagnostics;
using SharpCoreDB.VectorSearch.Artifacts;
using SharpCoreDB.VectorSearch.Index;

/// <summary>
/// Pins the public contract of the DiskANN engine (issue #967, spec 016 §3 G9, §5 US7, tasks T040–T043): the
/// engine identity, the distance sign convention, the effective beam floor and what "exhausted" means.
/// </summary>
/// <remarks>
/// <para>
/// The three identity strings are pinned <b>by value</b>: Munarium.NET builds an index version's fingerprint as
/// <c>EngineId + "@" + EngineRevision</c> (<c>Munarium.Store.SharpCoreDb/VectorIndexKind.cs</c>), so changing
/// <see cref="DiskAnnIndex.EngineRevision"/> silently renames somebody else's index versions and invalidates their
/// stored artifacts. That is why these assertions spell the literals out — editing the constant must break this test,
/// and whoever edits it then has to change the documented contract on purpose.
/// </para>
/// <para>
/// The behaviour assertions pin what the graph promises its callers: cosine distances are <c>1 - cos</c> (parallel 0,
/// orthogonal 1, antiparallel 2), the beam a query actually runs with is <c>max(k, L_search)</c>, a dimension
/// mismatch or a non-finite coordinate is refused before anything is allocated, and an empty index is
/// <i>exhausted</i> rather than cut by the beam.
/// </para>
/// </remarks>
public sealed class DiskAnnContractTests
{
    private const int Dimensions = 4;

    /// <summary>Pins the engine id the manifest and the artifact cache key are built from.</summary>
    [Fact]
    public void EngineId_IsDiskAnn()
    {
        Assert.Equal("diskann", DiskAnnIndex.EngineId);
    }

    /// <summary>
    /// Pins the engine revision — the half of the <c>EngineId@EngineRevision</c> fingerprint Munarium.NET stores.
    /// </summary>
    [Fact]
    public void EngineRevision_IsTheCSharpVamanaRevision()
    {
        Assert.Equal("1.0.0-csharp-vamana", DiskAnnIndex.EngineRevision);
    }

    /// <summary>Pins the envelope feature bit an approximate DiskANN artifact requires.</summary>
    [Fact]
    public void FeatureBit_IsTheVectorDiskAnnEnvelopeBit()
    {
        Assert.Equal(ArtifactFeatures.DiskAnn, DiskAnnIndex.FeatureBit);
        Assert.Equal("vector.diskann.v1", DiskAnnIndex.FeatureBit);
    }

    /// <summary>
    /// The manifest an index produces carries the pinned identity verbatim and requires the feature bit — so a reader
    /// that cannot serve <c>vector.diskann.v1</c> refuses the artifact instead of misreading it.
    /// </summary>
    [Fact]
    public void Manifest_CarriesThePinnedIdentityAndTheRequiredFeatureBit()
    {
        using var index = new DiskAnnIndex(DiskAnnConfig.Default(Dimensions));
        index.Add(1, new float[] { 1f, 0f, 0f, 0f });

        ArtifactManifest manifest = index.Manifest;

        EngineRef engine = Assert.Single(manifest.Engines);
        Assert.Equal("diskann", engine.EngineId);
        Assert.Equal("1.0.0-csharp-vamana", engine.EngineRevision);
        Assert.Contains("vector.diskann.v1", manifest.Reader.RequiredFeatures);
    }

    /// <summary>
    /// The distance sign convention: <c>1 - cos</c>, so parallel is 0, orthogonal is 1 and antiparallel is 2. A
    /// flipped sign (cos − 1) would still rank correctly and would quietly invert every stored distance.
    /// </summary>
    [Fact]
    public void CosineDistance_IsOneMinusCosine_ParallelZeroOrthogonalOneAntiparallelTwo()
    {
        float[] query = [1f, 0f, 0f, 0f];
        float[] parallel = [3f, 0f, 0f, 0f];
        float[] orthogonal = [0f, 2f, 0f, 0f];
        float[] antiparallel = [-5f, 0f, 0f, 0f];

        Assert.Equal(0f, DistanceMetrics.CosineDistance(query, parallel), 5);
        Assert.Equal(1f, DistanceMetrics.CosineDistance(query, orthogonal), 5);
        Assert.Equal(2f, DistanceMetrics.CosineDistance(query, antiparallel), 5);

        // The traversal evaluates the same formula with the query norm hoisted out of the loop: the hoisted form
        // must give the identical three values, bit for bit.
        float squaredNorm = DistanceMetrics.SquaredNorm(query);
        Assert.Equal(0f, DistanceMetrics.CosineDistanceWithQuerySquaredNorm(query, parallel, squaredNorm), 5);
        Assert.Equal(1f, DistanceMetrics.CosineDistanceWithQuerySquaredNorm(query, orthogonal, squaredNorm), 5);
        Assert.Equal(2f, DistanceMetrics.CosineDistanceWithQuerySquaredNorm(query, antiparallel, squaredNorm), 5);
    }

    /// <summary>
    /// The search returns those same signed distances: the answer for the three parity vectors is 0, 1 and 2, in that
    /// order — the convention as a caller sees it, not just as <see cref="DistanceMetrics"/> computes it.
    /// </summary>
    [Fact]
    public void Search_ReportsTheOneMinusCosineDistances()
    {
        using var index = new DiskAnnIndex(DiskAnnConfig.Default(Dimensions));
        index.Add(10, [3f, 0f, 0f, 0f]);      // parallel     → 0
        index.Add(20, [0f, 2f, 0f, 0f]);      // orthogonal   → 1
        index.Add(30, [-5f, 0f, 0f, 0f]);     // antiparallel → 2

        IReadOnlyList<VectorSearchResult> hits = index.Search([1f, 0f, 0f, 0f], k: 3);

        Assert.Equal(3, hits.Count);
        Assert.Equal(10, hits[0].Id);
        Assert.Equal(0f, hits[0].Distance, 5);
        Assert.Equal(20, hits[1].Id);
        Assert.Equal(1f, hits[1].Distance, 5);
        Assert.Equal(30, hits[2].Id);
        Assert.Equal(2f, hits[2].Distance, 5);
    }

    /// <summary>
    /// A vector of the wrong dimensionality is refused <b>before</b> the store touches its buffer: the store is
    /// filled to capacity first, so a check that ran after the grow would show a larger footprint here.
    /// </summary>
    [Fact]
    public void Add_WithWrongDimension_IsRefusedBeforeAnythingIsAllocated()
    {
        using var index = new DiskAnnIndex(DiskAnnConfig.Default(Dimensions));
        for (int i = 0; i < 4; i++)
        {
            index.Add(i, [i + 1f, 1f, 0f, 0f]);   // fills the initial capacity of 4
        }

        long footprintBefore = index.EstimatedMemoryBytes;

        _ = Assert.Throws<ArgumentException>(() => index.Add(99, [1f, 2f, 3f]));
        _ = Assert.Throws<ArgumentException>(() => index.Add(99, [1f, 2f, 3f, 4f, 5f]));

        Assert.Equal(4, index.Count);
        Assert.Equal(footprintBefore, index.EstimatedMemoryBytes);
    }

    /// <summary>
    /// A query of the wrong dimensionality is refused with the same wording, before the traversal starts.
    /// </summary>
    [Fact]
    public void Search_WithWrongDimension_IsRefused()
    {
        using var index = new DiskAnnIndex(DiskAnnConfig.Default(Dimensions));
        index.Add(1, [1f, 0f, 0f, 0f]);

        ArgumentException refusal = Assert.Throws<ArgumentException>(() => index.Search([1f, 0f], k: 1));

        Assert.Contains("index requires 4", refusal.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A non-finite coordinate is refused and leaves the index untouched: a NaN compares false against every
    /// distance and would silently poison the graph's ordering.
    /// </summary>
    /// <param name="coordinate">The non-finite value to refuse.</param>
    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    public void Add_WithNonFiniteValue_IsRefusedAndChangesNothing(float coordinate)
    {
        using var index = new DiskAnnIndex(DiskAnnConfig.Default(Dimensions));
        index.Add(1, [1f, 0f, 0f, 0f]);
        long footprintBefore = index.EstimatedMemoryBytes;

        ArgumentException refusal = Assert.Throws<ArgumentException>(() => index.Add(2, [1f, coordinate, 0f, 0f]));

        Assert.Contains("non-finite", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(1, index.Count);
        Assert.Equal(footprintBefore, index.EstimatedMemoryBytes);
    }

    /// <summary>
    /// The beam a query runs with is <c>max(k, L_search)</c>: the configured search list is a floor, and asking for
    /// more results than the floor raises the beam rather than capping the answer.
    /// </summary>
    [Fact]
    public void SearchDiagnosed_ReportsTheEffectiveBeamAsTheMaxOfKAndSearchList()
    {
        using var index = new DiskAnnIndex(new DiskAnnConfig
        {
            Dimensions = Dimensions,
            QuerySearchListSize = 100,
            ConstructionSearchListSize = 32,
            BuildPasses = 1,
        });
        for (int i = 0; i < 20; i++)
        {
            index.Add(i, [i + 1f, 1f, 0f, 0f]);
        }

        CandidateBatch<VectorSearchResult> underFloor = index.SearchDiagnosed([1f, 0f, 0f, 0f], k: 10);
        CandidateBatch<VectorSearchResult> overFloor = index.SearchDiagnosed([1f, 0f, 0f, 0f], k: 500);
        CandidateBatch<VectorSearchResult> explicitBeam =
            index.SearchDiagnosed([1f, 0f, 0f, 0f], k: 10, searchListSize: 250);

        Assert.Equal(100, underFloor.Diagnostics.SearchList);          // max(10, 100)
        Assert.Equal(100, underFloor.Diagnostics.CandidateLimit);
        Assert.Equal(500, overFloor.Diagnostics.SearchList);           // max(500, 100) — k raises the beam
        Assert.Equal(500, overFloor.Diagnostics.CandidateLimit);
        Assert.Equal(250, explicitBeam.Diagnostics.SearchList);        // max(10, 250) — the caller's beam
    }

    /// <summary>
    /// An index with nothing in it is <b>exhausted</b>, not cut: there was no graph to run out of, so the diagnostics
    /// say so and claim no distance was ever computed.
    /// </summary>
    [Fact]
    public void SearchDiagnosed_OnEmptyIndex_IsExhaustedAndComputesNoDistance()
    {
        using var index = new DiskAnnIndex(DiskAnnConfig.Default(Dimensions));

        CandidateBatch<VectorSearchResult> batch = index.SearchDiagnosed([1f, 0f, 0f, 0f], k: 10);

        Assert.Empty(batch.Candidates);
        Assert.Equal(0, batch.Diagnostics.Accepted);
        Assert.True(batch.Diagnostics.Exhausted, "an empty index is exhausted, not cut by the beam");
        Assert.Equal(0L, batch.Diagnostics.DistanceComputations);
        Assert.Equal(0L, batch.Diagnostics.Visited);
    }

    /// <summary>
    /// The other half of the contract: a narrow beam over a graph that still holds unvisited nodes is <b>cut</b>
    /// (<c>Exhausted = false</c>), so "exhausted" is a real signal and not a constant.
    /// </summary>
    [Fact]
    public void SearchDiagnosed_WithANarrowBeam_IsCutNotExhausted()
    {
        const int corpusDims = 8;
        var rng = new Random(7);
        using var index = new DiskAnnIndex(new DiskAnnConfig
        {
            Dimensions = corpusDims,
            QuerySearchListSize = 10,
            ConstructionSearchListSize = 32,
            BuildPasses = 1,
        });

        for (int i = 0; i < 400; i++)
        {
            var vector = new float[corpusDims];
            for (int d = 0; d < corpusDims; d++)
            {
                vector[d] = (float)(rng.NextDouble() * 2 - 1);
            }

            index.Add(i, vector);
        }

        var query = new float[corpusDims];
        for (int d = 0; d < corpusDims; d++)
        {
            query[d] = (float)(rng.NextDouble() * 2 - 1);
        }

        CandidateBatch<VectorSearchResult> batch = index.SearchDiagnosed(query, k: 5);

        Assert.Equal(5, batch.Candidates.Count);
        Assert.False(batch.Diagnostics.Exhausted, "a beam of 10 over 400 vectors cannot drain the frontier");
    }
}
