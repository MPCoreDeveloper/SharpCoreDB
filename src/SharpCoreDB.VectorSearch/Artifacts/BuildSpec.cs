// <copyright file="BuildSpec.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore model.rs BuildSpec.
// </copyright>

namespace SharpCoreDB.VectorSearch.Artifacts;

/// <summary>What kind of corpus a build spec describes.</summary>
public enum ScopeKind
{
    /// <summary>A collection of sources.</summary>
    Collection,

    /// <summary>A legacy shape reconstructed from a pre-spec version.</summary>
    LegacyShape,

    /// <summary>An index built directly over caller-supplied vectors (no chunk pipeline).</summary>
    Index,
}

/// <summary>The logical corpus scope. The id is authority-bearing, so it never enters a content hash.</summary>
public sealed record Scope
{
    /// <summary>Gets the scope kind.</summary>
    public ScopeKind Kind { get; init; }

    /// <summary>Gets the stable scope id.</summary>
    public string Id { get; init; } = string.Empty;
}

/// <summary>One source that contributed to the corpus.</summary>
public sealed record SourceRef
{
    /// <summary>Gets the stable source id.</summary>
    public string SourceId { get; init; } = string.Empty;

    /// <summary>Gets the logical, artifact-relative source path.</summary>
    public string LogicalPath { get; init; } = string.Empty;

    /// <summary>Gets the media type.</summary>
    public string MediaType { get; init; } = string.Empty;

    /// <summary>Gets the lowercase-hex SHA-256 of the source bytes.</summary>
    public string ContentSha256 { get; init; } = string.Empty;

    /// <summary>Gets an optional source revision.</summary>
    public string? Revision { get; init; }
}

/// <summary>The corpus snapshot the spec was built from.</summary>
public sealed record Snapshot
{
    /// <summary>Gets the monotonic watermark sequence.</summary>
    public long WatermarkSeq { get; init; }
}

/// <summary>The logical shape document's reference and version.</summary>
public sealed record ShapeRef
{
    /// <summary>Gets the shape reference.</summary>
    public string Ref { get; init; } = string.Empty;

    /// <summary>Gets the shape version.</summary>
    public int Version { get; init; } = 1;
}

/// <summary>The chunker and every effective parameter (defaults resolved).</summary>
public sealed record Chunker
{
    /// <summary>Gets the chunker name.</summary>
    public string Name { get; init; } = "none";

    /// <summary>Gets the chunker version.</summary>
    public string Version { get; init; } = "0";

    /// <summary>Gets the resolved parameters.</summary>
    public Dictionary<string, CanonicalParam> Params { get; init; } = new();
}

/// <summary>The extractor and its per-source outcome.</summary>
public sealed record Extractor
{
    /// <summary>Gets the extractor name.</summary>
    public string Name { get; init; } = "none";

    /// <summary>Gets the extractor version.</summary>
    public string Version { get; init; } = "0";

    /// <summary>Gets the extractor configuration.</summary>
    public Dictionary<string, CanonicalParam> Config { get; init; } = new();

    /// <summary>Gets one outcome per source; a silent difference would change the logical identity.</summary>
    public IReadOnlyList<ExtractionOutcome> PerSource { get; init; } = [];
}

/// <summary>What happened when a source was extracted.</summary>
public enum ExtractionStatus
{
    /// <summary>Text was extracted.</summary>
    Extracted,

    /// <summary>The source produced no text.</summary>
    Empty,

    /// <summary>The source was skipped by policy.</summary>
    Skipped,

    /// <summary>Extraction failed.</summary>
    Failed,
}

/// <summary>One source's extraction result.</summary>
public sealed record ExtractionOutcome
{
    /// <summary>Gets the source id.</summary>
    public string SourceId { get; init; } = string.Empty;

    /// <summary>Gets the outcome.</summary>
    public ExtractionStatus Outcome { get; init; }

    /// <summary>Gets the SHA-256 of the extracted text, when extraction produced text.</summary>
    public string? ExtractedTextSha256 { get; init; }

    /// <summary>Gets the extraction method, when recorded.</summary>
    public string? Method { get; init; }
}

/// <summary>How an embedder normalizes vectors. Stored as given; this declares the contract.</summary>
public enum Normalization
{
    /// <summary>Vectors are L2-normalized.</summary>
    L2,

    /// <summary>Vectors are stored as given.</summary>
    None,
}

/// <summary>The distance metric an embedder was trained for.</summary>
public enum Metric
{
    /// <summary>Cosine distance.</summary>
    Cosine,

    /// <summary>Euclidean / L2 distance.</summary>
    L2,

    /// <summary>Inner product (negative dot product in this engine).</summary>
    InnerProduct,
}

/// <summary>The embedder that produced the vectors.</summary>
public sealed record Embedder
{
    /// <summary>Gets the model identity.</summary>
    public string Model { get; init; } = string.Empty;

    /// <summary>Gets the vector dimensions.</summary>
    public int Dimensions { get; init; }

    /// <summary>Gets the normalization contract.</summary>
    public Normalization Normalization { get; init; }

    /// <summary>Gets the metric contract.</summary>
    public Metric Metric { get; init; }
}

/// <summary>A reference to the stop-term list, carried by hash so the list cannot drift under an id.</summary>
public sealed record StopTermsRef
{
    /// <summary>Gets the list reference.</summary>
    public string Ref { get; init; } = "none";

    /// <summary>Gets the lowercase-hex SHA-256 of the list.</summary>
    public string Sha256 { get; init; } = string.Empty;
}

/// <summary>The lexical index options that affect matching.</summary>
public sealed record LexicalIndexOptions
{
    /// <summary>Gets whether term positions are indexed (required for phrase rules).</summary>
    public bool Positions { get; init; } = true;

    /// <summary>Gets the case-folding policy.</summary>
    public string? CaseFolding { get; init; } = "lower";

    /// <summary>Gets the accent-folding policy.</summary>
    public string? AccentFolding { get; init; }
}

/// <summary>The analyzer contract recorded in the logical identity.</summary>
public sealed record LexicalAnalysis
{
    /// <summary>Gets the analyzer contract version.</summary>
    public int ContractVersion { get; init; } = 2;

    /// <summary>Gets the tokenizer id.</summary>
    public string Tokenizer { get; init; } = "none";

    /// <summary>Gets the stemmer id.</summary>
    public string Stemmer { get; init; } = "none";

    /// <summary>Gets the stop-term list reference.</summary>
    public StopTermsRef StopTerms { get; init; } = new();

    /// <summary>Gets the index options.</summary>
    public LexicalIndexOptions IndexOptions { get; init; } = new();
}

/// <summary>
/// The <b>logical</b> indexed corpus. Its canonical SHA-256 becomes <c>idx2-…</c> and deliberately
/// excludes the engine, its revision, the envelope format and every physical knob — an engine
/// upgrade must not invalidate a session's pin. Changing a source, the analyzer contract, the
/// chunker or the embedder <b>does</b> change it, because that changes what the index means.
/// </summary>
public sealed record BuildSpec
{
    /// <summary>Gets the spec format version.</summary>
    public int SpecVersion { get; init; } = 2;

    /// <summary>Gets the corpus scope.</summary>
    public Scope Scope { get; init; } = new();

    /// <summary>Gets the sources in builder-stream order; order is part of the identity.</summary>
    public IReadOnlyList<SourceRef> Sources { get; init; } = [];

    /// <summary>Gets the snapshot.</summary>
    public Snapshot Snapshot { get; init; } = new();

    /// <summary>Gets the shape reference.</summary>
    public ShapeRef Shape { get; init; } = new();

    /// <summary>Gets the chunker.</summary>
    public Chunker Chunker { get; init; } = new();

    /// <summary>Gets the extractor.</summary>
    public Extractor Extractor { get; init; } = new();

    /// <summary>Gets the embedder, or null for a lexical-only corpus.</summary>
    public Embedder? Embedder { get; init; }

    /// <summary>Gets the lexical analyzer contract.</summary>
    public LexicalAnalysis LexicalAnalysis { get; init; } = new();

    /// <summary>Gets whether this spec was reconstructed rather than recorded; such a hash is not replay input.</summary>
    public bool Reconstructed { get; init; }

    /// <summary>The logical identity: <c>idx2-</c> + SHA-256 of the canonical spec.</summary>
    public string IndexVersionId() => "idx2-" + CanonicalJson.CanonicalSha256(this);

    /// <summary>Validates the spec before it is hashed.</summary>
    /// <exception cref="ArtifactException">The spec cannot describe a corpus.</exception>
    public void Validate()
    {
        if (SpecVersion <= 0)
        {
            throw ArtifactException.Invalid($"build spec version {SpecVersion} is not positive");
        }

        if (string.IsNullOrWhiteSpace(Scope.Id))
        {
            throw ArtifactException.Invalid("build spec scope id is empty");
        }

        var sourceIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (string sourceId in Sources.Select(source => source.SourceId))
        {
            if (string.IsNullOrWhiteSpace(sourceId))
            {
                throw ArtifactException.Invalid("build spec holds a source with an empty id");
            }

            if (!sourceIds.Add(sourceId))
            {
                throw ArtifactException.Invalid($"build spec holds duplicate source id {sourceId}");
            }
        }

        if (Embedder is { } embedder && embedder.Dimensions <= 0)
        {
            throw ArtifactException.Invalid($"embedder {embedder.Model} declares {embedder.Dimensions} dimensions");
        }
    }
}

