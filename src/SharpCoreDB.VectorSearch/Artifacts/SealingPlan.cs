// <copyright file="SealingPlan.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore model.rs BuildSpec/BuildPlan.
// </copyright>

namespace SharpCoreDB.VectorSearch.Artifacts;

/// <summary>
/// The logical and physical documents a sealed shard is built from.
/// </summary>
/// <remarks>
/// <see cref="ShardWriter.Seal"/> deliberately takes both from the caller rather than inventing them:
/// the spec is the artifact's logical identity and the plan is its physical one, so a caller that
/// cannot state them cannot say what the artifact means. These factories produce a correct pair for a
/// shard over caller-supplied chunks (no extraction, no chunking, no lexical leg yet); a pipeline that
/// extracts and chunks builds its own spec and reuses <see cref="CreateBuildPlan"/>.
/// </remarks>
public static class SealingPlan
{
    /// <summary>
    /// The logical spec for a shard over caller-supplied chunks.
    /// </summary>
    /// <param name="scopeId">The stable corpus scope id (authority-bearing, never hashed).</param>
    /// <param name="dimensions">The embedding dimensionality, or null for a records-only shard.</param>
    /// <param name="metric">The metric the embeddings were trained for.</param>
    /// <param name="sources">The sources that contributed chunks, in builder-stream order.</param>
    /// <exception cref="ArtifactException">The resulting spec cannot describe a corpus.</exception>
    public static BuildSpec CreateBuildSpec(
        string scopeId,
        int? dimensions,
        Metric metric = Metric.Cosine,
        IReadOnlyList<SourceRef>? sources = null)
    {
        var spec = new BuildSpec
        {
            Scope = new Scope { Kind = ScopeKind.Collection, Id = scopeId },
            Sources = sources ?? [],
            Snapshot = new Snapshot { WatermarkSeq = 0 },
            Shape = new ShapeRef { Ref = "chunks", Version = 1 },
            Chunker = new Chunker { Name = "external", Version = "1" },
            Extractor = new Extractor { Name = "external", Version = "1" },
            Embedder = dimensions is int value
                ? new Embedder
                {
                    Model = "external",
                    Dimensions = value,
                    Normalization = Normalization.None,
                    Metric = metric,
                }
                : null,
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

        spec.Validate();
        return spec;
    }

    /// <summary>
    /// The physical plan that matches what <see cref="ShardWriter"/> actually writes.
    /// </summary>
    /// <param name="withVectors">Whether the shard has a vector leg.</param>
    /// <param name="withLexical">Whether the shard has a serialized lexical leg.</param>
    /// <param name="vectorEngineId">The engine the vector leg uses; the exact flat oracle when null.</param>
    /// <param name="vectorEngineRevision">The engine revision; the flat oracle's when null.</param>
    public static ArtifactBuildPlan CreateBuildPlan(
        bool withVectors,
        bool withLexical = false,
        string? vectorEngineId = null,
        string? vectorEngineRevision = null)
    {
        string engineId = vectorEngineId ?? FlatIndex.EngineId;
        string engineRevision = vectorEngineRevision ?? FlatIndex.EngineRevision;
        bool exact = string.Equals(engineId, FlatIndex.EngineId, StringComparison.Ordinal);
        VectorKind vectorKind = exact ? VectorKind.Exact : VectorKind.Approximate;
        string vectorEngineBecause;
        if (!withVectors)
        {
            vectorEngineBecause = "the caller sealed records without embeddings.";
        }
        else if (exact)
        {
            vectorEngineBecause = "the exact oracle is the only engine that can answer without a graph.";
        }
        else
        {
            vectorEngineBecause = "the caller sealed a prebuilt graph, so the artifact carries its vectors and adjacency.";
        }

        var features = new List<string> { ArtifactFeatures.Records };
        if (withVectors)
        {
            features.Add(exact ? ArtifactFeatures.Flat : SealedVectorIndex.FeatureBitFor(engineId));
        }

        if (withLexical)
        {
            features.Add(ArtifactFeatures.Lexical);
        }

        features.Sort(StringComparer.Ordinal);

        return new ArtifactBuildPlan
        {
            Envelope = new Envelope
            {
                FormatVersion = 1,
                FeatureBits = features,
            },
            Lexical = withLexical
                ? new LexicalEngine
                {
                    EngineId = "sharpcoredb-lexical",
                    EngineRevision = "1",
                    Positions = true,
                }
                : new LexicalEngine(),
            Vector = withVectors
                ? new VectorEngine
                {
                    EngineId = engineId,
                    EngineRevision = engineRevision,
                    Kind = vectorKind,
                }
                : null,
            Records = new RecordsFormat { Format = Records.ChunkRecords.CurrentFormat },
            Shaper = new Shaper
            {
                PolicyVersion = 1,
                Decisions =
                [
                    new ShaperDecision
                    {
                        Setting = "records.format",
                        Chosen = new CanonicalParam.Text(Records.ChunkRecords.CurrentFormat),
                        Because = "the shard is sealed in the format this reader writes and verifies.",
                    },
                    new ShaperDecision
                    {
                        Setting = "vector.engine",
                        Chosen = new CanonicalParam.Text(withVectors ? engineId : "none"),
                        Because = vectorEngineBecause,
                    },
                    new ShaperDecision
                    {
                        Setting = "lexical.engine",
                        Chosen = new CanonicalParam.Text(withLexical ? "sharpcoredb-lexical" : "none"),
                        Because = withLexical
                            ? "the caller serialized the BM25 index so the lexical leg travels with the artifact."
                            : "the caller sealed no lexical component.",
                    },
                ],
            },
        };
    }
}
