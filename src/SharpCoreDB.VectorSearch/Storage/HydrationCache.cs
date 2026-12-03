// <copyright file="HydrationCache.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore hydrate.rs.
// </copyright>

namespace SharpCoreDB.VectorSearch.Storage;

using SharpCoreDB.VectorSearch.Artifacts;

/// <summary>Where an artifact currently is.</summary>
public enum Residency
{
    /// <summary>Nothing on disk.</summary>
    Absent,

    /// <summary>A partial download exists (a crash or an in-flight hydration).</summary>
    Partial,

    /// <summary>Hydrated and sealed (COMPLETE present).</summary>
    Resident,

    /// <summary>A verification failure quarantined this key.</summary>
    Quarantined,
}

/// <summary>A hydrated, sealed artifact.</summary>
public sealed record ResidentArtifact(string ArtifactId, string Path, long Bytes);

/// <summary>
/// How hard the cache should work to keep an artifact resident. Ordered weakest-first, which is also
/// the eviction preference: an opportunistic artifact goes before a pinned one.
/// </summary>
/// <remarks>
/// Deliberately distinct from <see cref="Residency"/>, which is the artifact's <b>state</b> on disk
/// (absent / partial / resident / quarantined). This is the caller's <b>policy</b> for it; conflating
/// the two would make "pinned" look like a storage state.
/// </remarks>
public enum ResidencyClass
{
    /// <summary>Kept only while there is room (the default).</summary>
    Opportunistic,

    /// <summary>Prefetched ahead of demand; evictable before anything in use.</summary>
    StagedPrewarm,

    /// <summary>In use by a request path; evict only when nothing weaker is left.</summary>
    ServingRequired,

    /// <summary>Pinned by policy or a live lease; never evicted while pinned.</summary>
    Pinned,
}

/// <summary>
/// The cache's size ceiling and the level it evicts down to. A single high watermark makes the cache
/// evict exactly enough to fit one arrival, so the next arrival evicts again — the low watermark is
/// what stops that thrashing.
/// </summary>
public sealed record CacheBudget
{
    /// <summary>Initializes a budget; the low watermark defaults to three quarters of the high one.</summary>
    /// <param name="highWatermarkBytes">Eviction starts above this.</param>
    /// <param name="lowWatermarkBytes">Eviction stops at (or below) this; must be below the high one.</param>
    /// <exception cref="ArgumentException">The watermarks are inverted or non-positive.</exception>
    public CacheBudget(long highWatermarkBytes, long? lowWatermarkBytes = null)
    {
        if (highWatermarkBytes <= 0)
        {
            throw new ArgumentException(
                $"the high watermark must be positive (got {highWatermarkBytes})",
                nameof(highWatermarkBytes));
        }

        long low = lowWatermarkBytes ?? (highWatermarkBytes * 3 / 4);
        if (low <= 0 || low >= highWatermarkBytes)
        {
            throw new ArgumentException(
                $"the low watermark ({low}) must be positive and below the high watermark ({highWatermarkBytes})",
                nameof(lowWatermarkBytes));
        }

        HighWatermarkBytes = highWatermarkBytes;
        LowWatermarkBytes = low;
    }

    /// <summary>Gets the ceiling above which eviction starts.</summary>
    public long HighWatermarkBytes { get; }

    /// <summary>Gets the level eviction stops at.</summary>
    public long LowWatermarkBytes { get; }

    /// <summary>The default 256 MiB ceiling.</summary>
    public static CacheBudget Default { get; } = new(256L * 1024 * 1024);
}

/// <summary>One component's verified bytes, as produced by a fetch delegate.</summary>
public sealed record ComponentBytes(ArtifactComponent Component, byte[] Bytes);

/// <summary>
/// L1 hydration: brings an artifact from its store to a local directory, verifying as it goes, and
/// reclaims space when the cache grows past its high watermark.
/// </summary>
/// <remarks>
/// Hydration is <b>single-flight per key</b> and writes into a <c>.partial</c> directory, verifies
/// every component, fsyncs each file, then atomically renames to the sealed leaf and writes
/// <c>COMPLETE</c> last. A reader therefore never observes a half-written artifact at a sealed path,
/// and a crash leaves a <c>.partial</c> directory rather than a plausible-looking broken artifact.
/// A verification failure quarantines the key.
/// </remarks>
public sealed partial class HydrationCache
{
    /// <summary>The marker written LAST into a sealed artifact directory.</summary>
    public const string CompleteMarker = "COMPLETE";

    private readonly string _root;
    private readonly CacheBudget _budget;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Lazy<ResidentArtifact>> _inFlight = new(StringComparer.Ordinal);
    private readonly HashSet<string> _quarantined = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CachePolicy> _policy = new(StringComparer.Ordinal);

    /// <summary>Initialize the cache rooted at a directory.</summary>
    public HydrationCache(string root, CacheBudget? budget = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        _root = Path.GetFullPath(root);
        Directory.CreateDirectory(_root);
        _budget = budget ?? CacheBudget.Default;
    }

    /// <summary>Gets the resolved cache root.</summary>
    public string Root => _root;

    /// <summary>Gets the current state of a key.</summary>
    public Residency StateOf(ArtifactCacheKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        string relative = key.L1RelativePath();

        lock (_lock)
        {
            if (_quarantined.Contains(relative))
            {
                return Residency.Quarantined;
            }
        }

        string leaf = Leaf(key);
        if (File.Exists(Path.Combine(leaf, CompleteMarker)))
        {
            return Residency.Resident;
        }

        return Directory.Exists(leaf) || Directory.Exists(leaf + ".partial")
            ? Residency.Partial
            : Residency.Absent;
    }

    /// <summary>
    /// Hydrate a key, verifying every fetched component. Two concurrent calls for the same key share
    /// one hydration.
    /// </summary>
    /// <param name="key">The residency key.</param>
    /// <param name="fetch">Produces the components and their bytes.</param>
    public ResidentArtifact Hydrate(ArtifactCacheKey key, Func<IReadOnlyList<ComponentBytes>> fetch)
        => Hydrate(key, fetch, ResidencyClass.Opportunistic);

    /// <summary>
    /// Hydrate a key under a residency class, which decides how eagerly eviction may reclaim it.
    /// </summary>
    /// <param name="key">The residency key.</param>
    /// <param name="fetch">Produces the components and their bytes.</param>
    /// <param name="residencyClass">How hard to keep it; a later call can raise it, never silently lower it.</param>
    public ResidentArtifact Hydrate(
        ArtifactCacheKey key,
        Func<IReadOnlyList<ComponentBytes>> fetch,
        ResidencyClass residencyClass)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(fetch);

        string relative = key.L1RelativePath();

        lock (_lock)
        {
            if (_quarantined.Contains(relative))
            {
                throw ArtifactException.Integrity($"{relative} is quarantined; refusing to re-hydrate");
            }
        }

        // Already sealed: nothing to fetch, nothing to verify again.
        if (StateOf(key) == Residency.Resident)
        {
            string sealedPath = Leaf(relative);
            long sealedBytes = Directory.EnumerateFiles(sealedPath, "*", SearchOption.AllDirectories)
                .Sum(static f => new FileInfo(f).Length);
            Touch(relative, residencyClass);
            return new ResidentArtifact(key.ArtifactId, sealedPath, sealedBytes);
        }

        Lazy<ResidentArtifact> work;
        lock (_lock)
        {
            if (!_inFlight.TryGetValue(relative, out Lazy<ResidentArtifact>? existing))
            {
                existing = new Lazy<ResidentArtifact>(
                    () => HydrateCore(key, relative, fetch),
                    LazyThreadSafetyMode.ExecutionAndPublication);
                _inFlight[relative] = existing;
            }

            work = existing;
        }

        try
        {
            ResidentArtifact resident = work.Value;
            Touch(relative, residencyClass);
            return resident;
        }
        finally
        {
            lock (_lock)
            {
                _inFlight.Remove(relative);
            }
        }
    }

    /// <summary>
    /// Pin a key for the duration of a read: eviction skips a pinned key instead of deleting a file
    /// someone is using. Dispose the lease when the read is done.
    /// </summary>
    /// <param name="key">The residency key.</param>
    public IDisposable Lease(ArtifactCacheKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        string relative = key.L1RelativePath();

        lock (_lock)
        {
            if (!_policy.TryGetValue(relative, out CachePolicy? policy))
            {
                policy = new CachePolicy();
                _policy[relative] = policy;
            }

            policy.Pins++;
            policy.LastAccessUtc = DateTime.UtcNow;
        }

        return new LeaseHandle(this, relative);
    }

    /// <summary>Clear a quarantine so a repaired artifact can be hydrated again.</summary>
    /// <param name="key">The residency key.</param>
    /// <returns>True when the key was quarantined.</returns>
    public bool ClearQuarantine(ArtifactCacheKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_lock)
        {
            return _quarantined.Remove(key.L1RelativePath());
        }
    }

    /// <summary>Record a key's policy and recency; a class can be raised by a later call, never lowered.</summary>
    private void Touch(string relative, ResidencyClass residencyClass)
    {
        lock (_lock)
        {
            if (!_policy.TryGetValue(relative, out CachePolicy? policy))
            {
                policy = new CachePolicy();
                _policy[relative] = policy;
            }

            if (residencyClass > policy.Class)
            {
                policy.Class = residencyClass;
            }

            policy.LastAccessUtc = DateTime.UtcNow;
        }
    }

    /// <summary>The eviction view of a key: its class, whether a lease pins it, and when it was last used.</summary>
    private (ResidencyClass Class, bool Pinned, DateTime LastAccessUtc) PolicySnapshot(string relative)
    {
        lock (_lock)
        {
            return _policy.TryGetValue(relative, out CachePolicy? policy)
                ? (policy.Class, policy.Pins > 0, policy.LastAccessUtc)
                : (ResidencyClass.Opportunistic, false, DateTime.MinValue);
        }
    }

    private void Release(string relative)
    {
        lock (_lock)
        {
            if (_policy.TryGetValue(relative, out CachePolicy? policy) && policy.Pins > 0)
            {
                policy.Pins--;
            }
        }
    }

    /// <summary>One key's residency policy.</summary>
    private sealed class CachePolicy
    {
        public ResidencyClass Class { get; set; } = ResidencyClass.Opportunistic;

        public DateTime LastAccessUtc { get; set; } = DateTime.UtcNow;

        public int Pins { get; set; }
    }

    /// <summary>A live lease; disposing it releases the pin (once).</summary>
    private sealed class LeaseHandle(HydrationCache owner, string relative) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Release(relative);
            }
        }
    }

    /// <summary>The sealed directory for a key.</summary>
    public string Leaf(ArtifactCacheKey key)
        => Path.Combine(_root, key.IsolationDomain, key.LogicalVersionId, key.ArtifactId);

    private string Leaf(string relative)
    {
        string[] parts = relative.Split('/');
        return Path.Combine(_root, parts[0], parts[1], parts[2]);
    }

    /// <summary>Delete any partial directory left by a crash (call on startup).</summary>
    public int ReconcilePartials()
    {
        int removed = 0;
        foreach (string directory in Directory.EnumerateDirectories(_root, "*.partial", SearchOption.AllDirectories))
        {
            Directory.Delete(directory, recursive: true);
            removed++;
        }

        return removed;
    }
}
