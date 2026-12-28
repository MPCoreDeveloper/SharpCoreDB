// <copyright file="IndexArtifact.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.VectorSearch.Artifacts;

using SharpCoreDB.VectorSearch;

/// <summary>
/// Builds the v2 manifest for an in-memory vector index and verifies one index manifest against
/// another. One implementation for Flat, HNSW and DiskANN: the identity rules are a property of the
/// artifact contract, not of an engine, and three copies would drift.
/// </summary>
internal static class IndexArtifact
{
    /// <summary>
    /// Creates a v2 manifest whose logical spec is independent of the engine.
    /// </summary>
    /// <param name="quantization">
    /// The traversal quantization the engine built with, or <see langword="null"/> for none (issue #966). Physical,
    /// so it changes the artifact id and not the logical index version.
    /// </param>
    /// <param name="rescoreDepth">
    /// The full-precision re-score depth, or <see langword="null"/> when there is nothing to re-score (issue #966).
    /// </param>
    public static ArtifactManifest CreateManifest(
        VectorIndexType indexType,
        int dimensions,
        long count,
        DistanceFunction distanceFunction,
        string engineId,
        string engineRevision,
        string engineFeatureBit,
        VectorKind vectorKind,
        IReadOnlyDictionary<string, CanonicalParam>? graphParameters,
        IReadOnlyDictionary<string, CanonicalParam>? buildParameters,
        string? quantization = null,
        int? rescoreDepth = null)
    {
        var spec = new BuildSpec
        {
            Scope = new Scope { Kind = ScopeKind.Index, Id = "index/vector" },
            Sources = [],
            Snapshot = new Snapshot { WatermarkSeq = 0 },
            Shape = new ShapeRef { Ref = "vector-index", Version = 1 },
            Chunker = new Chunker(),
            Extractor = new Extractor(),
            Embedder = new Embedder
            {
                Model = "external",
                Dimensions = dimensions,
                Normalization = Normalization.None,
                Metric = MetricMapping.ToMetric(distanceFunction),
            },
            LexicalAnalysis = new LexicalAnalysis
            {
                ContractVersion = 0,
                Tokenizer = "none",
                Stemmer = "none",
                StopTerms = new StopTermsRef { Ref = "none", Sha256 = string.Empty },
                IndexOptions = new LexicalIndexOptions
                {
                    Positions = false,
                    CaseFolding = null,
                    AccentFolding = null,
                },
            },
            Reconstructed = false,
        };

        var plan = new ArtifactBuildPlan
        {
            Envelope = new Envelope
            {
                FormatVersion = 1,
                FeatureBits = new[] { ArtifactFeatures.InMemory, engineFeatureBit }
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(static feature => feature, StringComparer.Ordinal)
                    .ToArray(),
            },
            Lexical = new LexicalEngine(),
            Vector = new VectorEngine
            {
                EngineId = engineId,
                EngineRevision = engineRevision,
                Kind = vectorKind,
                Graph = graphParameters,

                // Issue #966: both fields are part of the hashed plan, so two builds with different quantization — or
                // the same quantization at a different re-score depth — are two artifacts. A null is emitted
                // explicitly by the canonicalizer, so the unquantized default hashes exactly as it did before.
                Quantization = quantization,
                RescoreDepth = rescoreDepth,
            },
            Records = new RecordsFormat { Format = "in-memory" },
            Shaper = new Shaper
            {
                PolicyVersion = 1,
                Decisions =
                [
                    new ShaperDecision
                    {
                        Setting = "index.engine",
                        Chosen = new CanonicalParam.Text(engineId),
                        Because = "the caller selected this index type when the index was built.",
                    },
                ],
            },
        };

        var buildParams = new Dictionary<string, CanonicalParam>(StringComparer.Ordinal);
        if (buildParameters is not null)
        {
            foreach ((string key, CanonicalParam value) in buildParameters)
            {
                buildParams[key] = value;
            }
        }

        return new ArtifactManifest
        {
            ManifestVersion = 2,
            FormatVersion = 1,
            Dimensions = dimensions,
            Count = count,
            IndexType = indexType,
            DistanceFunction = distanceFunction,
            BuildParams = buildParams,
            Engines =
            [
                new EngineRef
                {
                    Role = EngineRole.Vector,
                    EngineId = engineId,
                    EngineRevision = engineRevision,
                },
            ],
            Counts = ArtifactCounts.ForVectorIndex(count, dimensions),
            Reader = ReaderRange.V1(ArtifactFeatures.InMemory, engineFeatureBit),
            BuildSpec = spec,
            BuildPlan = plan,
        }.WithComputedIds();
    }

    /// <summary>Verifies one index manifest against an expected manifest (content-addressed).</summary>
    public static BuildResult Verify(ArtifactManifest current, ArtifactManifest expected)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(expected);

        ArtifactManifest recomputed;
        try
        {
            recomputed = expected.WithComputedId();
        }
        catch (ArtifactException e)
        {
            return new BuildResult.VerificationFailed(e.Message, current.ArtifactId);
        }

        // An id is the name of the bytes, not a field of them: a manifest reloaded from storage has
        // no id to hand back, and an absent claim is not evidence of tampering. The recomputed id is
        // what makes the comparison meaningful.
        bool claimedIdMatches =
            string.IsNullOrEmpty(expected.ArtifactId) ||
            string.Equals(current.ArtifactId, expected.ArtifactId, StringComparison.Ordinal);

        if (!string.Equals(current.ArtifactId, recomputed.ArtifactId, StringComparison.Ordinal) || !claimedIdMatches)
        {
            return new BuildResult.VerificationFailed(
                "Manifest hash mismatch - content changed or drifted",
                current.ArtifactId);
        }

        if (current.Count != expected.Count || current.Dimensions != expected.Dimensions)
        {
            return new BuildResult.VerificationFailed(
                $"Count or dimensions mismatch: current {current.Count}/{current.Dimensions}, " +
                $"expected {expected.Count}/{expected.Dimensions}",
                current.ArtifactId);
        }

        return new BuildResult.Success(current.ArtifactId, 0);
    }
}

