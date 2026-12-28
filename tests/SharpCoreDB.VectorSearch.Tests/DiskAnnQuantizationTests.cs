// <copyright file="DiskAnnQuantizationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.VectorSearch.Tests;

using SharpCoreDB.VectorSearch.Artifacts;
using SharpCoreDB.VectorSearch.Index;

/// <summary>
/// Issue #966 (spec 016 FR-016, plan §E8 step 1, task T044) — the optional scalar-quantized traversal: the graph
/// measures candidates against sq8 codes, re-scores its best <c>rescore_depth</c> of them at full precision, records
/// both in the artifact manifest so two quantized builds are two artifacts, and refuses the values it cannot honour.
/// </summary>
/// <remarks>
/// The tests pin the two numbers the epic asks for and say plainly what they are: recall at the <i>same</i>
/// <c>L_search</c> against the exact oracle, and the traversal footprint the codes save (one byte per dimension
/// against four). The float32 store stays in memory for the re-score, so the in-memory total grows — see
/// <see cref="ScalarQuantization_CostsOneBytePerDimensionAgainstFour_AndTheFloatStoreStays"/>.
/// </remarks>
public sealed class DiskAnnQuantizationTests
{
    private const int Dims = 16;
    private const int Count = 2000;
    private const int K = 10;

    /// <summary>
    /// Recall@10 at the same <c>L_search</c>: the quantized traversal must hold the recall the unquantized one has,
    /// and the gate is the floor a careless change would fall through. The message carries both numbers so a failure
    /// says what the two arms actually scored.
    /// </summary>
    [Fact]
    public void Search_WithScalarQuantization_HoldsRecallAtTheSameSearchList()
    {
        (float[][] vectors, float[][] queries) = Corpus();
        using DiskAnnIndex exact = Build(DiskAnnQuantization.None, rescoreDepth: 0, querySearchList: 64);
        using DiskAnnIndex quantized = Build(DiskAnnQuantization.Scalar8, rescoreDepth: 64, querySearchList: 64);
        using FlatIndex flat = Flat(vectors);

        double withoutQuantization = Recall(exact, flat, queries, beam: 64);
        double withQuantization = Recall(quantized, flat, queries, beam: 64);

        Assert.True(
            withQuantization >= 0.90,
            $"sq8 traversal lost too much recall: {withQuantization:P1} (unquantized at the same L_search=64: " +
            $"{withoutQuantization:P1})");

        Assert.True(
            withQuantization >= withoutQuantization - 0.05,
            $"sq8 traversal fell more than five points behind the exact one: {withQuantization:P1} vs " +
            $"{withoutQuantization:P1}");
    }

    /// <summary>
    /// The re-score is what makes the depth a real knob: with a depth at least k every reported distance is the exact
    /// one, and with a depth of zero the reported distances are the quantized approximations — which is why the
    /// default (no quantizer) records neither field.
    /// </summary>
    [Fact]
    public void Search_WithARescoreDepthAtLeastK_ReportsTheExactDistances()
    {
        (float[][] vectors, float[][] queries) = Corpus();
        using DiskAnnIndex rescored = Build(DiskAnnQuantization.Scalar8, rescoreDepth: K, querySearchList: 64);
        using DiskAnnIndex unrescored = Build(DiskAnnQuantization.Scalar8, rescoreDepth: 0, querySearchList: 64);

        float worstRescored = 0f;
        float worstUnrescored = 0f;
        foreach (float[] query in queries)
        {
            IReadOnlyList<VectorSearchResult> ordered = rescored.Search(query, K, 64);
            foreach (VectorSearchResult result in ordered)
            {
                worstRescored = Math.Max(worstRescored, Math.Abs(result.Distance - Exact(query, result.Id, vectors)));
            }

            foreach (VectorSearchResult result in unrescored.Search(query, K, 64))
            {
                worstUnrescored = Math.Max(
                    worstUnrescored,
                    Math.Abs(result.Distance - Exact(query, result.Id, vectors)));
            }

            for (int i = 1; i < ordered.Count; i++)
            {
                Assert.True(
                    ordered[i - 1].Distance <= ordered[i].Distance,
                    $"the re-scored answer is not ordered by distance at position {i}");
            }
        }

        Assert.True(
            worstRescored < 1e-4f,
            $"a re-scored distance is not the exact one: worst deviation {worstRescored:R}");
        Assert.True(
            worstUnrescored > worstRescored,
            $"re-score depth 0 reported distances as exact as depth {K}: worst deviation {worstUnrescored:R} " +
            $"against {worstRescored:R}");
    }

    /// <summary>
    /// The memory the codes save is measured against the store they replace: one byte per dimension against four, so
    /// 4× smaller. The float32 vectors stay in memory for the re-score, which is the honest half of the number: the
    /// in-memory index holds both, so its estimate <i>grows</i> by the codes. The unquantized default pays nothing.
    /// </summary>
    [Fact]
    public void ScalarQuantization_CostsOneBytePerDimensionAgainstFour_AndTheFloatStoreStays()
    {
        (float[][] vectors, _) = Corpus();
        using DiskAnnIndex plain = Build(DiskAnnQuantization.None, rescoreDepth: 0, querySearchList: 32);
        using DiskAnnIndex quantized = Build(DiskAnnQuantization.Scalar8, rescoreDepth: 32, querySearchList: 32);

        _ = plain.Search(vectors[0], K);
        _ = quantized.Search(vectors[0], K);

        Assert.False(plain.IsQuantized);
        Assert.Equal(0, plain.TraversalCodeBytes);
        Assert.Equal(0, plain.QuantizerCalibrationBytes);

        Assert.True(quantized.IsQuantized);
        Assert.Equal((long)Count * Dims, quantized.TraversalCodeBytes);
        Assert.Equal((long)Count * Dims * sizeof(float), quantized.FullPrecisionVectorBytes);
        Assert.Equal(4.0, (double)quantized.FullPrecisionVectorBytes / quantized.TraversalCodeBytes, 6);
        Assert.Equal(4 + ((long)Dims * sizeof(float) * 3), quantized.QuantizerCalibrationBytes);

        // The in-memory total grows: both stores are held. A saving at 1M vectors only exists once the full-precision
        // store stops living in RAM (epic #966, T045/T046).
        Assert.True(
            quantized.EstimatedMemoryBytes > plain.EstimatedMemoryBytes,
            "the quantized index holds both stores, so its estimate cannot shrink: " +
            $"{quantized.EstimatedMemoryBytes} vs {plain.EstimatedMemoryBytes}");
    }

    /// <summary>
    /// The manifest records the quantization and the re-score depth in the <i>physical</i> plan, so two builds with
    /// different quantization — or the same quantization at a different depth — are two artifacts, while the
    /// logical index version (which excludes physical knobs) does not move.
    /// </summary>
    [Fact]
    public void Manifest_RecordsBothFields_SoTwoQuantizedBuildsAreTwoArtifacts()
    {
        (float[][] vectors, _) = Corpus();
        ArtifactManifest plain = ManifestOf(vectors, DiskAnnQuantization.None, rescoreDepth: 0);
        ArtifactManifest shallow = ManifestOf(vectors, DiskAnnQuantization.Scalar8, rescoreDepth: 32);
        ArtifactManifest deep = ManifestOf(vectors, DiskAnnQuantization.Scalar8, rescoreDepth: 64);
        ArtifactManifest again = ManifestOf(vectors, DiskAnnQuantization.Scalar8, rescoreDepth: 64);

        Assert.Null(plain.BuildPlan!.Vector!.Quantization);
        Assert.Null(plain.BuildPlan.Vector.RescoreDepth);
        Assert.Equal("sq8", shallow.BuildPlan!.Vector!.Quantization);
        Assert.Equal(32, shallow.BuildPlan.Vector.RescoreDepth);
        Assert.Equal("sq8", deep.BuildPlan!.Vector!.Quantization);
        Assert.Equal(64, deep.BuildPlan.Vector.RescoreDepth);

        Assert.NotEqual(plain.ArtifactId, shallow.ArtifactId);
        Assert.NotEqual(shallow.ArtifactId, deep.ArtifactId);
        Assert.Equal(deep.ArtifactId, again.ArtifactId);

        // The quantization is physical: three builds over the same rows are one logical index version.
        Assert.Equal(plain.IndexVersionId, shallow.IndexVersionId);
        Assert.Equal(shallow.IndexVersionId, deep.IndexVersionId);
    }

    /// <summary>
    /// The default build's artifact id is pinned <b>by value</b>: the unquantized index writes neither manifest field,
    /// so an artifact created before issue #966 still names the same bytes. Editing the manifest shape without
    /// meaning to breaks this test on purpose.
    /// </summary>
    [Fact]
    public void Manifest_ForTheDefaultBuild_KeepsTheArtifactIdItHadBeforeIssue966()
    {
        using var index = new DiskAnnIndex(DiskAnnConfig.Default(4));
        index.Add(1, [1f, 0f, 0f, 0f]);
        index.Add(2, [0f, 1f, 0f, 0f]);
        index.Add(3, [0f, 0f, 1f, 0f]);

        Assert.Equal(
            "71f7b33aa2c52109c959e626cb376a2656837f78420d88b9014cdf9ff812c3e2",
            index.Manifest.ArtifactId);
    }

    /// <summary>
    /// A re-score depth outside its bound is refused when the index is constructed, not when a query stumbles on it.
    /// </summary>
    /// <param name="rescoreDepth">The depth to refuse.</param>
    [Theory]
    [InlineData(-1)]
    [InlineData(-64)]
    [InlineData(DiskAnnConfig.MaxRescoreDepth + 1)]
    public void Config_WithARescoreDepthOutsideItsBound_IsRefused(int rescoreDepth)
    {
        ArgumentOutOfRangeException refusal = Assert.Throws<ArgumentOutOfRangeException>(
            () => new DiskAnnIndex(new DiskAnnConfig
            {
                Dimensions = Dims,
                Quantization = DiskAnnQuantization.Scalar8,
                RescoreDepth = rescoreDepth,
            }));

        Assert.Contains("rescore_depth", refusal.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A re-score depth with no quantizer is refused: an exact traversal has nothing to re-score, and accepting the
    /// value would promise a behaviour that does not exist.
    /// </summary>
    [Fact]
    public void Config_WithARescoreDepthButNoQuantizer_IsRefused()
    {
        ArgumentOutOfRangeException refusal = Assert.Throws<ArgumentOutOfRangeException>(
            () => new DiskAnnIndex(new DiskAnnConfig
            {
                Dimensions = Dims,
                Quantization = DiskAnnQuantization.None,
                RescoreDepth = 32,
            }));

        Assert.Contains("rescore_depth needs quantization = sq8", refusal.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A quantization the engine has no code for is refused — the two defined values are the whole surface.
    /// </summary>
    /// <param name="quantization">The undefined value.</param>
    [Theory]
    [InlineData(2)]
    [InlineData(7)]
    [InlineData(-1)]
    public void Config_WithAQuantizationTheEngineDoesNotHave_IsRefused(int quantization)
    {
        ArgumentOutOfRangeException refusal = Assert.Throws<ArgumentOutOfRangeException>(
            () => new DiskAnnIndex(new DiskAnnConfig
            {
                Dimensions = Dims,
                Quantization = (DiskAnnQuantization)quantization,
            }));

        Assert.Contains("quantization must be none or sq8", refusal.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A quantized graph cannot travel in the v1 graph component: it carries neither the codes nor the calibration, so
    /// a restore would quietly answer at full precision under a manifest that says sq8. The refusal names the
    /// quantization instead.
    /// </summary>
    [Fact]
    public void ToGraphBytes_OfAQuantizedIndex_IsRefused()
    {
        (float[][] vectors, _) = Corpus();
        using DiskAnnIndex quantized = Build(DiskAnnQuantization.Scalar8, rescoreDepth: 32, querySearchList: 32);
        _ = quantized.Search(vectors[0], K);

        ArtifactException refusal = Assert.Throws<ArtifactException>(() => quantized.ToGraphBytes());

        Assert.Equal(ArtifactErrorKind.Unsupported, refusal.Kind);
        Assert.Contains("sq8", refusal.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The incremental paths keep the code store in step: a row appended to a live quantized graph is findable, and
    /// so is a row whose vector was rewritten — the code has to follow the vector, or the traversal would keep
    /// measuring the old one.
    /// </summary>
    [Fact]
    public void Search_AfterAnInsertAndAnUpdate_KeepsTheCodesInStep()
    {
        (float[][] vectors, _) = Corpus();
        using DiskAnnIndex quantized = Build(DiskAnnQuantization.Scalar8, rescoreDepth: 32, querySearchList: 32);
        _ = quantized.Search(vectors[0], K);

        // A row appended to the live graph: its code is written before it is linked in, and the row is findable.
        float[] appended = Direction();
        quantized.Add(Count + 1, appended);
        Assert.Contains(quantized.Search(appended, K, 32), result => result.Id == Count + 1);

        // The same id rewritten with a vector that points somewhere else entirely: the code follows the vector.
        float[] rewritten = [.. vectors[0]];
        quantized.Add(Count + 1, rewritten);
        Assert.Contains(quantized.Search(vectors[0], K, 32), result => result.Id == Count + 1);
        Assert.Equal(Count + 1, quantized.Count);
    }

    /// <summary>
    /// The quantized traversal is deterministic: calibration and the build's own searches run in parallel, and two
    /// builds of the same data must agree id for id and distance for distance.
    /// </summary>
    [Fact]
    public void Search_WithScalarQuantization_IsDeterministic()
    {
        (float[][] vectors, float[][] queries) = Corpus();
        using DiskAnnIndex first = Build(DiskAnnQuantization.Scalar8, rescoreDepth: 16, querySearchList: 32);
        using DiskAnnIndex second = Build(DiskAnnQuantization.Scalar8, rescoreDepth: 16, querySearchList: 32);

        foreach (float[] query in queries)
        {
            IReadOnlyList<VectorSearchResult> left = first.Search(query, K, 32);
            IReadOnlyList<VectorSearchResult> right = second.Search(query, K, 32);

            Assert.Equal(left.Count, right.Count);
            for (int i = 0; i < left.Count; i++)
            {
                Assert.Equal(left[i].Id, right[i].Id);
                Assert.Equal(left[i].Distance, right[i].Distance);
            }
        }
    }

    /// <summary>
    /// The Euclidean arm of the quantized traversal keeps the metric: with a re-score depth of at least k the top
    /// result's distance is the exact L2 distance, not a cosine or a squared one.
    /// </summary>
    [Fact]
    public void Search_WithScalarQuantizationAndEuclidean_ReportsTheExactEuclideanDistance()
    {
        (float[][] vectors, float[][] queries) = Corpus();
        using var index = new DiskAnnIndex(new DiskAnnConfig
        {
            Dimensions = Dims,
            DistanceFunction = DistanceFunction.Euclidean,
            ConstructionSearchListSize = 64,
            QuerySearchListSize = 64,
            BuildPasses = 1,
            Quantization = DiskAnnQuantization.Scalar8,
            RescoreDepth = K,
        });
        for (int i = 0; i < Count; i++)
        {
            index.Add(i, vectors[i]);
        }

        float[] query = queries[0];
        VectorSearchResult closest = index.Search(query, 1, 64)[0];

        Assert.Equal(
            DistanceMetrics.EuclideanDistance(query, vectors[(int)closest.Id]),
            closest.Distance,
            1e-4f);
    }

    /// <summary>The deterministic corpus every test measures on: seeded, so the numbers are reproducible.</summary>
    /// <returns>The vectors and the queries (drawn from the vectors, as <c>DiskAnnTuningTests</c> does).</returns>
    private static (float[][] Vectors, float[][] Queries) Corpus()
    {
        var rng = new Random(11);
        var vectors = new float[Count][];
        for (int i = 0; i < Count; i++)
        {
            var v = new float[Dims];
            for (int d = 0; d < Dims; d++)
            {
                v[d] = (float)(rng.NextDouble() * 2 - 1);
            }

            vectors[i] = v;
        }

        var queries = new float[40][];
        for (int q = 0; q < queries.Length; q++)
        {
            queries[q] = vectors[rng.Next(Count)];
        }

        return (vectors, queries);
    }

    /// <summary>Builds a DiskANN index over <see cref="Count"/> corpus vectors with the given settings.</summary>
    /// <param name="quantization">The traversal quantization.</param>
    /// <param name="rescoreDepth">The full-precision re-score depth.</param>
    /// <param name="querySearchList">The configured query beam (the same in both arms of a recall comparison).</param>
    /// <returns>The index, with rows added but no graph built yet.</returns>
    private static DiskAnnIndex Build(DiskAnnQuantization quantization, int rescoreDepth, int querySearchList)
    {
        var index = new DiskAnnIndex(new DiskAnnConfig
        {
            Dimensions = Dims,
            MaxNeighbors = 32,
            ConstructionSearchListSize = 64,
            QuerySearchListSize = querySearchList,
            BuildPasses = 2,
            Quantization = quantization,
            RescoreDepth = rescoreDepth,
        });

        (float[][] vectors, _) = Corpus();
        for (int i = 0; i < Count; i++)
        {
            index.Add(i, vectors[i]);
        }

        return index;
    }

    /// <summary>
    /// A vector that points where no corpus vector does — the appended row of the incremental test has to be findable
    /// on its own merits, not by being a copy of a row that is already in the graph.
    /// </summary>
    /// <returns>The vector.</returns>
    private static float[] Direction()
    {
        var vector = new float[Dims];
        vector[0] = 1f;
        vector[Dims - 1] = -1f;
        return vector;
    }

    /// <summary>The exact oracle over the same corpus.</summary>
    /// <param name="vectors">The corpus vectors.</param>
    /// <returns>A flat index.</returns>
    private static FlatIndex Flat(float[][] vectors)
    {
        var flat = new FlatIndex(Dims, DistanceFunction.Cosine);
        for (int i = 0; i < vectors.Length; i++)
        {
            flat.Add(i, vectors[i]);
        }

        return flat;
    }

    /// <summary>The manifest one build over <paramref name="vectors"/> produces.</summary>
    /// <param name="vectors">The corpus vectors.</param>
    /// <param name="quantization">The traversal quantization.</param>
    /// <param name="rescoreDepth">The full-precision re-score depth.</param>
    /// <returns>The artifact manifest.</returns>
    private static ArtifactManifest ManifestOf(float[][] vectors, DiskAnnQuantization quantization, int rescoreDepth)
    {
        using var index = new DiskAnnIndex(new DiskAnnConfig
        {
            Dimensions = Dims,
            ConstructionSearchListSize = 64,
            QuerySearchListSize = 32,
            BuildPasses = 1,
            Quantization = quantization,
            RescoreDepth = rescoreDepth,
        });

        for (int i = 0; i < vectors.Length; i++)
        {
            index.Add(i, vectors[i]);
        }

        return index.Manifest;
    }

    /// <summary>The exact distance from a query to one corpus vector.</summary>
    /// <param name="query">The query.</param>
    /// <param name="id">The corpus id, which is the slot.</param>
    /// <param name="vectors">The corpus.</param>
    /// <returns>The exact cosine distance.</returns>
    private static float Exact(float[] query, long id, float[][] vectors)
        => DistanceMetrics.CosineDistance(query, vectors[(int)id]);

    /// <summary>Recall@k of an index against the exact oracle, the measurement the epic asks for.</summary>
    /// <param name="index">The approximate index.</param>
    /// <param name="flat">The exact oracle.</param>
    /// <param name="queries">The queries.</param>
    /// <param name="beam">The search list both arms run with.</param>
    /// <returns>The fraction of the oracle's top-k the index returned.</returns>
    private static double Recall(DiskAnnIndex index, FlatIndex flat, float[][] queries, int beam)
    {
        int matched = 0;
        foreach (float[] query in queries)
        {
            var truth = new HashSet<long>();
            foreach (VectorSearchResult exact in flat.Search(query, K))
            {
                truth.Add(exact.Id);
            }

            foreach (VectorSearchResult approx in index.Search(query, K, beam))
            {
                if (truth.Contains(approx.Id))
                {
                    matched++;
                }
            }
        }

        return (double)matched / (queries.Length * K);
    }
}
