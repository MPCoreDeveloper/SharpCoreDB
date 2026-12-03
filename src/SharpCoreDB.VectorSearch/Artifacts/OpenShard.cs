// <copyright file="OpenShard.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore shard.rs OpenShard + verify.rs.
// </copyright>

namespace SharpCoreDB.VectorSearch.Artifacts;

using SharpCoreDB.VectorSearch.Records;
using SharpCoreDB.VectorSearch.Store;

/// <summary>
/// An opened, verified artifact: records, an exact vector oracle and the probes that proved it answers.
/// </summary>
/// <remarks>
/// <para>
/// Opening is fail-closed and ordered: fetch the manifest bytes → prove they hash to the expected
/// artifact id → parse and re-hash the document → validate limits and reader capabilities → fetch and
/// verify every component → load the readers → run the probes. Nothing an engine reads has skipped a
/// check, and every declared value is bounded before it is used to allocate.
/// </para>
/// <para>
/// An opened shard is a snapshot. Publishing a newer generation does not change what an already-open
/// shard returns, because it holds its own verified bytes.
/// </para>
/// </remarks>
public sealed class OpenShard : IDisposable
{
    private readonly Dictionary<string, ChunkRecord> _recordsById;
    private readonly IReadOnlyList<ChunkRecord> _records;
    private IVectorIndex? _vectors;
    private ILexicalComponentReader? _lexical;

    private OpenShard(
        IReadOnlyList<ChunkRecord> records,
        IVectorIndex? vectors,
        ILexicalComponentReader? lexical,
        ArtifactManifest manifest,
        BuildSpec spec,
        ArtifactBuildPlan plan)
    {
        _records = records;
        _vectors = vectors;
        _lexical = lexical;
        Manifest = manifest;
        BuildSpec = spec;
        BuildPlan = plan;

        _recordsById = new Dictionary<string, ChunkRecord>(records.Count, StringComparer.Ordinal);
        foreach (ChunkRecord record in records)
        {
            _recordsById[record.ChunkId] = record;
        }
    }

    /// <summary>Gets the verified manifest (with its computed <c>artifact_id</c>).</summary>
    public ArtifactManifest Manifest { get; }

    /// <summary>Gets the physical content id.</summary>
    public string ArtifactId => Manifest.ArtifactId;

    /// <summary>Gets the logical index version.</summary>
    public string IndexVersionId => Manifest.IndexVersionId;

    /// <summary>Gets the build spec parsed from the sealed component, proven to reproduce the logical id.</summary>
    public BuildSpec BuildSpec { get; }

    /// <summary>Gets the build plan parsed from the sealed component, proven to reproduce the plan hash.</summary>
    public ArtifactBuildPlan BuildPlan { get; }

    /// <summary>Gets every record, in sealed order.</summary>
    public IReadOnlyList<ChunkRecord> Records => _records;

    /// <summary>Gets the number of records.</summary>
    public int Count => _records.Count;

    /// <summary>Gets a value indicating whether the artifact carries a vector leg.</summary>
    public bool HasVectorLeg => _vectors is not null;

    /// <summary>Gets a value indicating whether the artifact carries a lexical leg this reader loaded.</summary>
    public bool HasLexicalLeg => _lexical is not null;

    /// <summary>Look one record up by its stable chunk id.</summary>
    /// <param name="chunkId">The chunk id.</param>
    /// <returns>The record, or null when the artifact does not hold it.</returns>
    public ChunkRecord? Record(string chunkId)
    {
        ArgumentException.ThrowIfNullOrEmpty(chunkId);
        return _recordsById.TryGetValue(chunkId, out ChunkRecord? record) ? record : null;
    }

    /// <summary>Dispose the loaded vector oracle.</summary>
    public void Dispose()
    {
        _vectors?.Dispose();
        _vectors = null;
    }

    /// <summary>
    /// Open a sealed artifact, verifying it before anything is served.
    /// </summary>
    /// <param name="store">The store the artifact was sealed into.</param>
    /// <param name="expectedArtifactId">The id the caller believes it is opening.</param>
    /// <param name="capabilities">The reader's envelope; defaults to <see cref="ReaderCapabilities.V1"/>.</param>
    /// <param name="limits">The limits applied before any allocation; defaults to <see cref="ArtifactLimits.Default"/>.</param>
    /// <exception cref="ArtifactException">The artifact is missing, incoherent, too large for this
    /// reader, cannot be served by it, or does not answer its own probes.</exception>
    public static OpenShard Open(
        IArtifactStore store,
        string expectedArtifactId,
        ReaderCapabilities? capabilities = null,
        ArtifactLimits? limits = null,
        Func<byte[], ILexicalComponentReader>? lexicalFactory = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrEmpty(expectedArtifactId);

        capabilities ??= ReaderCapabilities.V1();
        limits ??= ArtifactLimits.Default;

        byte[] manifestBytes = ReadRequired(store, ArtifactComponentPaths.Manifest, limits);
        ArtifactVerifier.VerifyManifestBytes(manifestBytes, expectedArtifactId);

        ArtifactManifest manifest = ArtifactManifestCodec.FromBytes(manifestBytes, expectedArtifactId);

        // Limits and capabilities are checked BEFORE a single component is fetched or allocated.
        ArtifactVerifier.ValidateManifest(manifest, limits, capabilities);

        var components = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (ArtifactComponent component in manifest.Components)
        {
            components[component.Path] = ReadVerified(store, component, limits);
        }

        RequireComponentHash(manifest, ArtifactComponentPaths.BuildSpec, manifest.BuildSpecSha256);
        RequireComponentHash(manifest, ArtifactComponentPaths.BuildPlan, manifest.ArtifactPlanSha256);

        BuildSpec spec = ArtifactManifestCodec.FromBuildSpecBytes(
            Component(components, ArtifactComponentPaths.BuildSpec),
            manifest.IndexVersionId);

        ArtifactBuildPlan plan = ArtifactManifestCodec.FromBuildPlanBytes(
            Component(components, ArtifactComponentPaths.BuildPlan),
            manifest.ArtifactPlanSha256);

        IReadOnlyList<ChunkRecord> records = ChunkRecords.Read(
            Component(components, ArtifactComponentPaths.RecordsBody),
            Component(components, ArtifactComponentPaths.RecordsIndex),
            plan.Records.Format);

        if (records.Count != manifest.Counts.Chunks)
        {
            throw ArtifactException.Integrity(
                $"the manifest declares {manifest.Counts.Chunks} chunks, the records component holds {records.Count}");
        }

        IVectorIndex? vectors = null;
        try
        {
            if (plan.Vector is not null)
            {
                bool flat = string.Equals(plan.Vector.EngineId, FlatIndex.EngineId, StringComparison.Ordinal);
                if (flat)
                {
                    FlatVectorComponentData data = FlatVectorComponent.Read(
                        Component(components, ArtifactComponentPaths.FlatVector),
                        limits);

                    if (data.Count != manifest.Counts.Vectors || data.Dimensions != manifest.Counts.Dimensions ||
                        data.Dimensions != manifest.Dimensions)
                    {
                        throw ArtifactException.Integrity(
                            $"the vector component holds {data.Count} rows of {data.Dimensions} dimensions, the manifest " +
                            $"declares {manifest.Counts.Vectors} of {manifest.Counts.Dimensions}");
                    }

                    if (data.Count != records.Count)
                    {
                        throw ArtifactException.Integrity(
                            $"the vector component holds {data.Count} rows but the records component holds {records.Count}; " +
                            "a row id would name a chunk that is not there");
                    }

                    var exact = new FlatIndex(data.Dimensions, manifest.DistanceFunction);
                    for (int i = 0; i < data.Ids.Length; i++)
                    {
                        exact.Add(data.Ids[i], data.Values.AsSpan(i * data.Dimensions, data.Dimensions));
                    }

                    vectors = exact;
                }
                else
                {
                    byte[] graphBytes = Component(components, ArtifactComponentPaths.GraphVector);
                    try
                    {
                        vectors = SealedVectorIndex.FromBytes(plan.Vector.EngineId, graphBytes);
                    }
                    catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException)
                    {
                        throw ArtifactException.Integrity($"the sealed graph does not load: {e.Message}");
                    }

                    if (vectors.Count != manifest.Counts.Vectors ||
                        vectors.Dimensions != manifest.Counts.Dimensions ||
                        vectors.Dimensions != manifest.Dimensions)
                    {
                        throw ArtifactException.Integrity(
                            $"the sealed graph holds {vectors.Count} vectors of {vectors.Dimensions} dimensions, the manifest " +
                            $"declares {manifest.Counts.Vectors} of {manifest.Counts.Dimensions}");
                    }

                    if (vectors.Count != records.Count)
                    {
                        throw ArtifactException.Integrity(
                            $"the sealed graph holds {vectors.Count} vectors but the records component holds {records.Count}; " +
                            "a graph id would name a chunk that is not there");
                    }
                }
            }
            else if (components.ContainsKey(ArtifactComponentPaths.FlatVector) ||
                     components.ContainsKey(ArtifactComponentPaths.GraphVector))
            {
                throw ArtifactException.Invalid(
                    "the artifact carries a vector component but its plan declares no vector engine");
            }
        }
        catch
        {
            vectors?.Dispose();
            throw;
        }

        ILexicalComponentReader? lexical = null;
        bool withLexical = plan.Lexical.EngineId is { Length: > 0 } lexicalEngine &&
            !string.Equals(lexicalEngine, "none", StringComparison.Ordinal);

        if (withLexical)
        {
            byte[] lexicalBytes = Component(components, ArtifactComponentPaths.Lexical);
            if (lexicalFactory is not null)
            {
                try
                {
                    lexical = lexicalFactory(lexicalBytes);
                }
                catch (Exception e) when (e is InvalidDataException or NotSupportedException or ArgumentException)
                {
                    throw ArtifactException.Integrity($"the lexical component does not load: {e.Message}");
                }

                if (lexical.DocumentCount > records.Count)
                {
                    throw ArtifactException.Integrity(
                        $"the lexical component holds {lexical.DocumentCount} documents, more than the " +
                        $"{records.Count} records in the artifact");
                }
            }
        }
        else if (components.ContainsKey(ArtifactComponentPaths.Lexical))
        {
            throw ArtifactException.Invalid(
                "the artifact carries a lexical component but its plan declares no lexical engine");
        }

        var shard = new OpenShard(records, vectors, lexical, manifest, spec, plan);
        try
        {
            foreach (ProbeResult result in shard.RunProbes())
            {
                if (!result.Ok)
                {
                    throw ArtifactException.Integrity(
                        $"probe {result.ProbeId} ({result.Kind}) failed: {result.Detail}");
                }
            }

            return shard;
        }
        catch
        {
            shard.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Search the sealed vector leg, mapping each hit's row id back to its chunk id.
    /// </summary>
    /// <param name="query">The query vector; its length must equal the artifact's dimensions.</param>
    /// <param name="k">The number of candidates to return.</param>
    /// <exception cref="ArtifactException">The artifact has no vector leg.</exception>
    /// <exception cref="ArgumentException">The query has the wrong dimensionality.</exception>
    public IReadOnlyList<ShardCandidate> VectorCandidates(ReadOnlySpan<float> query, int k)
    {
        IVectorIndex vectors = _vectors
            ?? throw ArtifactException.Unsupported("this artifact has no vector leg");

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(k);

        IReadOnlyList<VectorSearchResult> hits = vectors.Search(query, k);
        var candidates = new List<ShardCandidate>(hits.Count);
        foreach (VectorSearchResult hit in hits)
        {
            candidates.Add(new ShardCandidate(ChunkIdFor(hit.Id), hit.Id, hit.Distance));
        }

        return candidates;
    }

    /// <summary>
    /// Search the sealed lexical leg, mapping each hit's row id back to its chunk id.
    /// </summary>
    /// <param name="query">The raw query text.</param>
    /// <param name="k">The number of candidates to return.</param>
    /// <exception cref="ArtifactException">The artifact's lexical leg was not loaded: open it with a
    /// lexical reader factory to make a sealed lexical component searchable.</exception>
    public IReadOnlyList<LexicalShardCandidate> LexicalCandidates(string query, int k)
    {
        ILexicalComponentReader lexical = _lexical
            ?? throw ArtifactException.Unsupported(
                "this artifact's lexical leg was not loaded; open it with a lexical reader factory");

        ArgumentException.ThrowIfNullOrEmpty(query);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(k);

        IReadOnlyList<LexicalCandidate> hits = lexical.Search(query, k);
        var candidates = new List<LexicalShardCandidate>(hits.Count);
        foreach (LexicalCandidate hit in hits)
        {
            candidates.Add(new LexicalShardCandidate(ChunkIdFor(hit.DocumentId), hit.DocumentId, hit.Score));
        }

        return candidates;
    }

    /// <summary>
    /// Execute every probe the manifest declares.
    /// </summary>
    /// <returns>One result per probe, in manifest order.</returns>
    /// <exception cref="ArtifactException">A probe's kind cannot be answered by this artifact at all
    /// (<see cref="ArtifactErrorKind.Unsupported"/>); a probe that merely observed the wrong thing is a
    /// failed <see cref="ProbeResult"/> instead.</exception>
    public IReadOnlyList<ProbeResult> RunProbes()
    {
        var results = new List<ProbeResult>(Manifest.Probes.Count);
        foreach (ArtifactProbe probe in Manifest.Probes)
        {
            results.Add(RunProbe(probe));
        }

        return results;
    }

    private ProbeResult RunProbe(ArtifactProbe probe)
    {
        try
        {
            return probe.Kind switch
            {
                ProbeKind.Record => RunRecordProbe(probe),
                ProbeKind.Vector when _vectors is not null => RunVectorProbe(probe),
                ProbeKind.Vector => throw ArtifactException.Unsupported(
                    $"probe {probe.Id} is a vector probe but the artifact has no vector leg"),
                ProbeKind.Lexical when _lexical is not null => RunLexicalProbe(probe),
                ProbeKind.Lexical => throw ArtifactException.Unsupported(
                    $"probe {probe.Id} is a lexical probe but no lexical leg was loaded"),
                _ => throw ArtifactException.Unsupported(
                    $"probe {probe.Id} asks for {probe.Kind}, which this reader cannot answer yet"),
            };
        }
        catch (ArtifactException e) when (e.Kind == ArtifactErrorKind.Invalid)
        {
            // A malformed probe is the artifact's fault, but it is not a reason to throw a caller's
            // whole read away: it is reported, and the open path turns it into a refusal.
            return new ProbeResult(probe.Id, probe.Kind, false, e.Message);
        }
    }

    private ProbeResult RunRecordProbe(ArtifactProbe probe)
    {
        var resolved = new List<ChunkRecord>(probe.Expect.ChunkIds.Count);
        foreach (string chunkId in probe.Expect.ChunkIds)
        {
            ChunkRecord? record = Record(chunkId);
            if (record is null)
            {
                return new ProbeResult(probe.Id, probe.Kind, false, $"expected chunk {chunkId} is not in the artifact");
            }

            resolved.Add(record);
        }

        if (probe.Expect.ResultSha256 is { Length: 64 } expected)
        {
            string got = ArtifactProbe.HashRecords(resolved);
            if (!string.Equals(got, expected, StringComparison.Ordinal))
            {
                return new ProbeResult(
                    probe.Id,
                    probe.Kind,
                    false,
                    $"the resolved records hash to {got}, the probe expects {expected}");
            }
        }

        return new ProbeResult(probe.Id, probe.Kind, true, $"resolved {resolved.Count} record(s)");
    }

    private ProbeResult RunLexicalProbe(ArtifactProbe probe)
    {
        if (string.IsNullOrWhiteSpace(probe.Query))
        {
            throw ArtifactException.Invalid($"probe {probe.Id} is a lexical probe with no query text");
        }

        int k = Math.Max(1, probe.Expect.ChunkIds.Count);
        IReadOnlyList<LexicalShardCandidate> candidates = LexicalCandidates(probe.Query, k);

        var ids = new List<string>(candidates.Count);
        foreach (LexicalShardCandidate candidate in candidates)
        {
            ids.Add(candidate.ChunkId);
        }

        if (probe.Expect.ChunkIds.Count > 0 &&
            !ids.SequenceEqual(probe.Expect.ChunkIds, StringComparer.Ordinal))
        {
            return new ProbeResult(
                probe.Id,
                probe.Kind,
                false,
                $"search returned [{string.Join(", ", ids)}], the probe expects " +
                $"[{string.Join(", ", probe.Expect.ChunkIds)}]");
        }

        if (probe.Expect.ResultSha256 is { Length: 64 } expected)
        {
            string got = ArtifactProbe.HashChunkIds(ids);
            if (!string.Equals(got, expected, StringComparison.Ordinal))
            {
                return new ProbeResult(
                    probe.Id,
                    probe.Kind,
                    false,
                    $"the candidates hash to {got}, the probe expects {expected}");
            }
        }

        return new ProbeResult(probe.Id, probe.Kind, true, $"returned {ids.Count} candidate(s)");
    }

    private ProbeResult RunVectorProbe(ArtifactProbe probe)
    {
        if (string.IsNullOrWhiteSpace(probe.Query))
        {
            throw ArtifactException.Invalid($"probe {probe.Id} is a vector probe with no query vector");
        }

        float[] query;
        try
        {
            query = VectorSerializer.FromJson(probe.Query);
        }
        catch (ArgumentException e)
        {
            throw ArtifactException.Invalid($"probe {probe.Id} query is not a float array: {e.Message}");
        }

        int k = Math.Max(1, probe.Expect.ChunkIds.Count);
        IReadOnlyList<ShardCandidate> candidates = VectorCandidates(query, k);
        var ids = new List<string>(candidates.Count);
        foreach (ShardCandidate candidate in candidates)
        {
            ids.Add(candidate.ChunkId);
        }

        if (probe.Expect.ChunkIds.Count > 0 &&
            !ids.SequenceEqual(probe.Expect.ChunkIds, StringComparer.Ordinal))
        {
            return new ProbeResult(
                probe.Id,
                probe.Kind,
                false,
                $"search returned [{string.Join(", ", ids)}], the probe expects " +
                $"[{string.Join(", ", probe.Expect.ChunkIds)}]");
        }

        if (probe.Expect.ResultSha256 is { Length: 64 } expected)
        {
            string got = ArtifactProbe.HashChunkIds(ids);
            if (!string.Equals(got, expected, StringComparison.Ordinal))
            {
                return new ProbeResult(
                    probe.Id,
                    probe.Kind,
                    false,
                    $"the candidates hash to {got}, the probe expects {expected}");
            }
        }

        return new ProbeResult(probe.Id, probe.Kind, true, $"returned {ids.Count} candidate(s)");
    }

    private string ChunkIdFor(long vectorId)
    {
        if (vectorId < 0 || vectorId >= _records.Count)
        {
            throw ArtifactException.Integrity(
                $"vector id {vectorId} has no record row in a {_records.Count}-row artifact");
        }

        return _records[(int)vectorId].ChunkId;
    }

    private static byte[] ReadRequired(IArtifactStore store, string path, ArtifactLimits limits)
    {
        if (!store.Exists(path))
        {
            throw ArtifactException.Integrity($"required component {path} is missing");
        }

        // An untrusted file's size is bounded before it is read into memory.
        long length = store.HeadComponent(path);
        if (length > limits.MaxComponentBytes)
        {
            throw ArtifactException.Limit(
                $"component {path} is {length} bytes, limit is {limits.MaxComponentBytes}");
        }

        return store.GetComponent(path);
    }

    private static byte[] ReadVerified(IArtifactStore store, ArtifactComponent component, ArtifactLimits limits)
    {
        byte[] bytes = ReadRequired(store, component.Path, limits);
        ArtifactVerifier.VerifyComponent(component, bytes);
        return bytes;
    }

    private static byte[] Component(IReadOnlyDictionary<string, byte[]> components, string path)
        => components.TryGetValue(path, out byte[]? bytes)
            ? bytes
            : throw ArtifactException.Integrity(
                $"the manifest does not declare the required component {path}");

    private static void RequireComponentHash(ArtifactManifest manifest, string path, string expected)
    {
        ArtifactComponent? component = null;
        foreach (ArtifactComponent candidate in manifest.Components)
        {
            if (string.Equals(candidate.Path, path, StringComparison.Ordinal))
            {
                component = candidate;
                break;
            }
        }

        if (component is null)
        {
            throw ArtifactException.Invalid($"the manifest declares no {path} component");
        }

        if (!string.Equals(component.Sha256, expected, StringComparison.Ordinal))
        {
            throw ArtifactException.Integrity(
                $"the {path} component hashes to {component.Sha256}, the manifest records {expected}");
        }
    }
}
