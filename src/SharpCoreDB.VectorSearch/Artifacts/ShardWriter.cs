// <copyright file="ShardWriter.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore shard.rs ShardWriter.
// </copyright>

namespace SharpCoreDB.VectorSearch.Artifacts;

using System.Security.Cryptography;
using System.Text;
using SharpCoreDB.VectorSearch.Records;
using SharpCoreDB.VectorSearch.Store;

/// <summary>
/// Accumulates prepared chunks and seals them into an artifact: records, an exact flat vector
/// component, the canonical spec and plan, and a manifest computed from the component hashes.
/// </summary>
/// <remarks>
/// The writer refuses what would make an artifact unopenable or unverifiable — a duplicate chunk id, a
/// vector shard with a chunk that has no embedding, a zero-dimension vector leg, a plan whose records
/// format or feature bits do not describe what this writer produces — instead of sealing a plausible
/// artifact that fails later. Component bytes are written by <see cref="Seal"/>; the manifest is
/// published by <see cref="SealedArtifact.PublishManifest"/>, last.
/// </remarks>
public sealed class ShardWriter
{
    private readonly List<PreparedChunk> _chunks = [];
    private readonly HashSet<string> _chunkIds = new(StringComparer.Ordinal);
    private readonly List<ArtifactProbe> _probes = [];
    private readonly HashSet<string> _probeIds = new(StringComparer.Ordinal);
    private int? _dimensions;
    private LexicalComponent? _lexical;
    private SealedVectorGraph? _vectorGraph;

    /// <summary>Gets the number of chunks added so far.</summary>
    public int Count => _chunks.Count;

    /// <summary>Gets the number of probes added so far.</summary>
    public int ProbeCount => _probes.Count;

    /// <summary>Gets the embedding dimensions seen so far, when any chunk carries an embedding.</summary>
    public int? Dimensions => _dimensions;

    /// <summary>Add one prepared chunk.</summary>
    /// <exception cref="ArtifactException">The chunk id is empty or duplicated, a path is not a
    /// normalized relative path, the text hash does not describe the text, or the embedding is empty,
    /// non-finite or a different size than an earlier one.</exception>
    public ShardWriter Add(PreparedChunk chunk)
    {
        ArgumentNullException.ThrowIfNull(chunk);

        if (string.IsNullOrWhiteSpace(chunk.ChunkId))
        {
            throw ArtifactException.Invalid("a prepared chunk needs a chunk id");
        }

        if (string.IsNullOrWhiteSpace(chunk.SourceId))
        {
            throw ArtifactException.Invalid($"chunk {chunk.ChunkId} needs a source id");
        }

        if (string.IsNullOrWhiteSpace(chunk.SourcePath))
        {
            throw ArtifactException.Invalid($"chunk {chunk.ChunkId} needs a source path");
        }

        // A source path is artifact-relative and logical; a host-shaped path in a sealed record is the
        // same defect the component-path check exists to prevent.
        ArtifactVerifier.NormalizeComponentPath(chunk.SourcePath);

        if (_chunkIds.Contains(chunk.ChunkId))
        {
            throw ArtifactException.Invalid($"duplicate chunk id {chunk.ChunkId}");
        }

        if (chunk.Embedding is { } embedding)
        {
            if (embedding.Count == 0)
            {
                throw ArtifactException.Invalid($"chunk {chunk.ChunkId} carries an empty embedding");
            }

            for (int i = 0; i < embedding.Count; i++)
            {
                if (!float.IsFinite(embedding[i]))
                {
                    // A NaN makes every comparison false and quietly sorts the row wherever the scan
                    // happens to leave it, so a sealed artifact must never contain one.
                    throw ArtifactException.Invalid(
                        $"chunk {chunk.ChunkId} holds a non-finite value at dimension {i}");
                }
            }

            if (_dimensions is int seen && seen != embedding.Count)
            {
                throw ArtifactException.Invalid(
                    $"chunk {chunk.ChunkId} has {embedding.Count} dimensions, an earlier chunk has {seen}");
            }

            _dimensions = embedding.Count;
        }

        if (chunk.TextSha256 is { Length: > 0 } claimed)
        {
            if (claimed.Length != 64)
            {
                throw ArtifactException.Invalid(
                    $"chunk {chunk.ChunkId} declares a {claimed.Length}-char text hash (expected 64)");
            }

            string computed = HashText(chunk.Text);
            if (!string.Equals(claimed, computed, StringComparison.Ordinal))
            {
                throw ArtifactException.Invalid(
                    $"chunk {chunk.ChunkId} claims text hash {claimed}, but its text hashes to {computed}");
            }
        }

        _chunkIds.Add(chunk.ChunkId);
        _chunks.Add(chunk);
        return this;
    }

    /// <summary>Add one probe; a probe is the only thing that turns "the hashes matched" into "the index answers".</summary>
    /// <exception cref="ArtifactException">The probe is invalid or its id is duplicated.</exception>
    public ShardWriter AddProbe(ArtifactProbe probe)
    {
        ArgumentNullException.ThrowIfNull(probe);
        probe.Validate();

        if (_probeIds.Contains(probe.Id))
        {
            throw ArtifactException.Invalid($"duplicate probe id {probe.Id}");
        }

        _probeIds.Add(probe.Id);
        _probes.Add(probe);
        return this;
    }

    /// <summary>The lowercase-hex SHA-256 of a chunk's UTF-8 text (the value a sealed record carries).</summary>
    public static string HashText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    /// <summary>
    /// Add the serialized lexical component. The bytes stay opaque to this writer — it hashes and seals
    /// them — so the artifact layer does not have to understand the lexical format.
    /// </summary>
    /// <param name="component">The component bytes and the counts they declare.</param>
    /// <exception cref="ArtifactException">The component is empty, declares negative counts, or a
    /// component was already added.</exception>
    public ShardWriter AddLexical(LexicalComponent component)
    {
        ArgumentNullException.ThrowIfNull(component);

        if (component.Bytes is null || component.Bytes.Length == 0)
        {
            throw ArtifactException.Invalid("a lexical component needs bytes");
        }

        if (component.Documents < 0 || component.Terms < 0)
        {
            throw ArtifactException.Invalid(
                $"a lexical component declares {component.Documents} documents and {component.Terms} terms");
        }

        if (_lexical is not null)
        {
            throw ArtifactException.Invalid("a shard holds one lexical component; one was already added");
        }

        _lexical = component;
        return this;
    }

    /// <summary>
    /// Add a sealed graph vector component (HNSW or DiskANN): the vectors and their adjacency travel
    /// with the artifact instead of being rebuilt on open.
    /// </summary>
    /// <remarks>
    /// A shard has <b>one</b> vector leg. With a graph the vectors live in the graph, so a chunk that
    /// also carries an embedding is refused rather than silently ignored — and the graph's ids must be
    /// the chunk row positions, the same invariant the flat component relies on.
    /// </remarks>
    /// <param name="graph">The engine, its bytes and the counts they declare.</param>
    /// <exception cref="ArtifactException">The graph is unusable, or a vector leg was already added.</exception>
    public ShardWriter AddVectorGraph(SealedVectorGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);

        if (graph.Bytes is null || graph.Bytes.Length == 0)
        {
            throw ArtifactException.Invalid("a sealed graph component needs bytes");
        }

        if (graph.Dimensions <= 0)
        {
            throw ArtifactException.Invalid(
                $"a sealed graph component declares {graph.Dimensions} dimensions");
        }

        if (graph.Count < 0)
        {
            throw ArtifactException.Invalid($"a sealed graph component declares {graph.Count} vectors");
        }

        // Throws for an engine this package cannot serve, which is the right place to find out.
        _ = SealedVectorIndex.FeatureBitFor(graph.EngineId);

        if (_vectorGraph is not null)
        {
            throw ArtifactException.Invalid("a shard holds one vector component; a graph was already added");
        }

        _vectorGraph = graph;
        return this;
    }

    /// <summary>
    /// Seal the accumulated chunks into the store: component bytes first, then a manifest computed from
    /// their hashes. The manifest is not published here — call
    /// <see cref="SealedArtifact.PublishManifest"/> when the artifact is complete.
    /// </summary>
    /// <param name="spec">The logical identity.</param>
    /// <param name="plan">The physical realization; it must describe what this writer produces.</param>
    /// <param name="store">Where the components are written.</param>
    /// <exception cref="ArtifactException">The chunk set and the spec/plan contradict each other.</exception>
    public SealedArtifact Seal(BuildSpec spec, ArtifactBuildPlan plan, IArtifactStore store)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(store);

        spec.Validate();
        plan.Validate();

        if (!string.Equals(plan.Records.Format, ChunkRecords.CurrentFormat, StringComparison.Ordinal))
        {
            throw ArtifactException.Unsupported(
                $"plan records format '{plan.Records.Format}' is not '{ChunkRecords.CurrentFormat}'");
        }

        RequireFeature(plan, ArtifactFeatures.Records);

        bool withVectors = plan.Vector is not null;
        bool withGraph = _vectorGraph is not null;
        int dimensions = spec.Embedder?.Dimensions ?? 0;

        if (withGraph)
        {
            if (plan.Vector is null ||
                !string.Equals(plan.Vector.EngineId, _vectorGraph!.EngineId, StringComparison.Ordinal))
            {
                throw ArtifactException.Invalid(
                    $"the plan's vector engine '{plan.Vector?.EngineId ?? "none"}' does not match the sealed " +
                    $"graph's '{_vectorGraph!.EngineId}'");
            }

            if (dimensions > 0 && dimensions != _vectorGraph.Dimensions)
            {
                throw ArtifactException.Invalid(
                    $"the spec declares {dimensions} dimensions, the sealed graph {_vectorGraph.Dimensions}");
            }

            if (_vectorGraph.Count > _chunks.Count)
            {
                throw ArtifactException.Invalid(
                    $"the sealed graph declares {_vectorGraph.Count} vectors, more than the " +
                    $"{_chunks.Count} chunks being sealed");
            }

            RequireFeature(plan, SealedVectorIndex.FeatureBitFor(_vectorGraph.EngineId));
            dimensions = _vectorGraph.Dimensions;
        }
        else if (withVectors)
        {
            if (dimensions <= 0)
            {
                throw ArtifactException.Invalid(
                    "a vector shard needs a build spec with an embedder of positive dimensions");
            }

            RequireFeature(plan, ArtifactFeatures.Flat);
        }
        else if (dimensions > 0)
        {
            throw ArtifactException.Invalid(
                "the spec declares an embedder, but the plan builds no vector engine");
        }

        bool withLexical = plan.Lexical.EngineId is { Length: > 0 } lexicalEngine &&
            !string.Equals(lexicalEngine, "none", StringComparison.Ordinal);

        if (withLexical && _lexical is null)
        {
            throw ArtifactException.Invalid(
                "the plan declares a lexical engine but no lexical component was added");
        }

        if (!withLexical && _lexical is not null)
        {
            throw ArtifactException.Invalid(
                "a lexical component was added but the plan declares no lexical engine");
        }

        if (withLexical)
        {
            RequireFeature(plan, ArtifactFeatures.Lexical);
            if (_lexical!.Documents > _chunks.Count)
            {
                throw ArtifactException.Invalid(
                    $"the lexical component declares {_lexical.Documents} documents, more than the " +
                    $"{_chunks.Count} chunks being sealed");
            }
        }

        var records = new List<ChunkRecord>(_chunks.Count);
        var ids = new List<long>(_chunks.Count);
        var values = new List<float>(withVectors ? _chunks.Count * dimensions : 0);

        for (int i = 0; i < _chunks.Count; i++)
        {
            PreparedChunk chunk = _chunks[i];

            if (withGraph)
            {
                if (chunk.Embedding is not null)
                {
                    throw ArtifactException.Invalid(
                        $"chunk {chunk.ChunkId} carries an embedding, but a graph shard keeps its vectors " +
                        "in the sealed graph");
                }
            }
            else if (withVectors)
            {
                IReadOnlyList<float>? embedding = chunk.Embedding
                    ?? throw ArtifactException.Invalid(
                        $"chunk {chunk.ChunkId} has no embedding but the plan builds a vector leg");
                if (embedding.Count != dimensions)
                {
                    throw ArtifactException.Invalid(
                        $"chunk {chunk.ChunkId} has {embedding.Count} dimensions, the spec declares {dimensions}");
                }

                // The row id is the row's position in the shard: the opener maps a hit back to its
                // record by id, so the two components cannot disagree about which chunk a distance
                // belongs to.
                ids.Add(i);
                for (int d = 0; d < dimensions; d++)
                {
                    values.Add(embedding[d]);
                }
            }
            else if (chunk.Embedding is not null)
            {
                throw ArtifactException.Invalid(
                    $"chunk {chunk.ChunkId} carries an embedding but the plan builds no vector leg");
            }

            records.Add(ToRecord(chunk));
        }

        RecordsBlob recordsBlob = ChunkRecords.Write(records, plan.Records.Format);
        var components = new List<SealedComponent>
        {
            new(ArtifactComponentPaths.RecordsBody, ArtifactComponentPurpose.Records, recordsBlob.Body),
            new(ArtifactComponentPaths.RecordsIndex, ArtifactComponentPurpose.Records, recordsBlob.Index),
            new(ArtifactComponentPaths.BuildSpec, ArtifactComponentPurpose.ManifestSidecar, CanonicalJson.CanonicalBytes(spec)),
            new(ArtifactComponentPaths.BuildPlan, ArtifactComponentPurpose.ManifestSidecar, CanonicalJson.CanonicalBytes(plan)),
        };

        if (withGraph)
        {
            components.Add(new SealedComponent(
                ArtifactComponentPaths.GraphVector,
                ArtifactComponentPurpose.Vector,
                _vectorGraph!.Bytes));
        }
        else if (withVectors)
        {
            components.Add(new SealedComponent(
                ArtifactComponentPaths.FlatVector,
                ArtifactComponentPurpose.Vector,
                FlatVectorComponent.Write(dimensions, ids, values)));
        }

        if (_lexical is not null)
        {
            components.Add(new SealedComponent(
                ArtifactComponentPaths.Lexical,
                ArtifactComponentPurpose.Lexical,
                _lexical.Bytes));
        }

        ArtifactComponent[] declared = components
            .Select(static component => new ArtifactComponent
            {
                Path = component.Path,
                Purpose = component.Purpose,
                BytesLen = component.Bytes.LongLength,
                Sha256 = ArtifactVerifier.Sha256Hex(component.Bytes),
                Required = true,
            })
            .ToArray();

        var engines = new List<EngineRef> { RecordsEngineRef() };
        if (withLexical)
        {
            engines.Add(LexicalEngineRef());
        }

        if (withGraph)
        {
            engines.Add(new EngineRef
            {
                Role = EngineRole.Vector,
                EngineId = _vectorGraph!.EngineId,
                EngineRevision = plan.Vector?.EngineRevision ?? string.Empty,
            });
        }
        else if (withVectors)
        {
            engines.Add(FlatEngineRef());
        }

        var features = new List<string> { ArtifactFeatures.Records };
        if (withLexical)
        {
            features.Add(ArtifactFeatures.Lexical);
        }

        if (withGraph)
        {
            features.Add(SealedVectorIndex.FeatureBitFor(_vectorGraph!.EngineId));
        }
        else if (withVectors)
        {
            features.Add(ArtifactFeatures.Flat);
        }

        long vectorCount = withGraph ? _vectorGraph!.Count : records.Count;

        ArtifactManifest manifest = new ArtifactManifest
        {
            ManifestVersion = 2,
            FormatVersion = plan.Envelope.FormatVersion,
            Dimensions = withVectors ? dimensions : 0,
            Count = withVectors ? vectorCount : 0,
            IndexType = withGraph ? SealedVectorIndex.IndexTypeFor(_vectorGraph!.EngineId) : VectorIndexType.Flat,
            DistanceFunction = spec.Embedder is { } embedder
                ? MetricMapping.ToDistanceFunction(embedder.Metric)
                : DistanceFunction.Cosine,
            Engines = engines,
            Components = declared,
            Counts = new ArtifactCounts
            {
                Chunks = records.Count,
                Documents = records.Select(static record => record.SourceId).Distinct(StringComparer.Ordinal).LongCount(),
                Terms = _lexical?.Terms ?? 0,
                Vectors = withVectors ? vectorCount : null,
                Dimensions = withVectors ? dimensions : null,
            },
            Reader = ReaderRange.V1([.. features]),
            Probes = [.. _probes],
            BuildSpec = spec,
            BuildPlan = plan,
        }.WithComputedIds();

        // Self-check before writing: a manifest this reader would refuse must never reach a store.
        ArtifactVerifier.ValidateManifest(manifest, ArtifactLimits.Default, ReaderCapabilities.V1());

        foreach (SealedComponent component in components)
        {
            store.PutComponent(component.Path, component.Bytes);
        }

        return new SealedArtifact
        {
            Manifest = manifest,
            Components = [.. components.Select(static component => component.Path)],
        };
    }

    private static ChunkRecord ToRecord(PreparedChunk chunk) => new()
    {
        ChunkId = chunk.ChunkId,
        SourceId = chunk.SourceId,
        SourcePath = chunk.SourcePath,
        NodeId = chunk.NodeId,
        Ordinal = chunk.Ordinal,
        Text = chunk.Text,
        TextSha256 = chunk.TextSha256 ?? HashText(chunk.Text),
        Metadata = chunk.Metadata,
    };

    private static void RequireFeature(ArtifactBuildPlan plan, string feature)
    {
        if (!plan.Envelope.FeatureBits.Contains(feature, StringComparer.Ordinal))
        {
            throw ArtifactException.Invalid($"the plan's envelope does not declare {feature}");
        }
    }

    private static EngineRef RecordsEngineRef() => new()
    {
        Role = EngineRole.Records,
        EngineId = "sharpcoredb-records",
        EngineRevision = "2",
    };

    private static EngineRef FlatEngineRef() => new()
    {
        Role = EngineRole.Vector,
        EngineId = FlatIndex.EngineId,
        EngineRevision = FlatIndex.EngineRevision,
    };

    private static EngineRef LexicalEngineRef() => new()
    {
        Role = EngineRole.Lexical,
        EngineId = "sharpcoredb-lexical",
        EngineRevision = "1",
    };

    private readonly record struct SealedComponent(string Path, ArtifactComponentPurpose Purpose, byte[] Bytes);
}
