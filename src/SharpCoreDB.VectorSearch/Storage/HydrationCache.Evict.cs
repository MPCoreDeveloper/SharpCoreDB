// <copyright file="HydrationCache.Evict.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.VectorSearch.Storage;

using SharpCoreDB.VectorSearch.Artifacts;

/// <summary>Hydration core and eviction for <see cref="HydrationCache"/>.</summary>
public sealed partial class HydrationCache
{
    private ResidentArtifact HydrateCore(ArtifactCacheKey key, string relative, Func<IReadOnlyList<ComponentBytes>> fetch)
    {
        string leaf = Leaf(relative);
        string partial = leaf + ".partial";

        if (Directory.Exists(partial))
        {
            Directory.Delete(partial, recursive: true);
        }

        Directory.CreateDirectory(partial);

        long total = 0;
        try
        {
            foreach (ComponentBytes item in fetch())
            {
                // Length and hash are both checked BEFORE anything is sealed.
                ArtifactVerifier.VerifyComponent(item.Component, item.Bytes);
                total += item.Bytes.Length;

                string target = Path.Combine(partial, item.Component.Path.Replace('/', Path.DirectorySeparatorChar));
                string? directory = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                using var stream = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
                stream.Write(item.Bytes);
                stream.Flush(flushToDisk: true);
            }

            // COMPLETE is written LAST inside .partial, so a sealed leaf always means "fully verified".
            File.WriteAllText(Path.Combine(partial, CompleteMarker), key.ArtifactId);

            if (Directory.Exists(leaf))
            {
                Directory.Delete(leaf, recursive: true);
            }

            string? parent = Path.GetDirectoryName(leaf);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            Directory.Move(partial, leaf);

            EvictIfNeeded(total, leaf);
            return new ResidentArtifact(key.ArtifactId, leaf, total);
        }
        catch (ArtifactException)
        {
            TryDelete(partial);
            lock (_lock)
            {
                _quarantined.Add(relative);
            }

            throw;
        }
        catch (IOException)
        {
            TryDelete(partial);
            throw;
        }
    }

    /// <summary>
    /// Reclaim space down to the high watermark, sparing the leaf a hydration has just sealed.
    /// </summary>
    /// <param name="incoming">Bytes of the artifact just sealed (counted once, not once per resident).</param>
    /// <param name="keepLeaf">The absolute sealed path that must not become its own eviction victim.</param>
    /// <remarks>
    /// Two rules matter and both were once wrong here. The sealed leaf is already on disk when this
    /// runs, so counting it among the residents AND adding <paramref name="incoming"/> counted it
    /// twice and evicted an artifact that would have fit. And an artifact larger than the whole
    /// budget used to be the first (sometimes only) victim, so hydration returned a path that no
    /// longer existed. A verified artifact the caller just asked for is admitted even when it alone
    /// exceeds the watermark; everything else is evicted oldest-first to make room.
    /// </remarks>
    private void EvictIfNeeded(long incoming, string keepLeaf)
    {
        var leaves = new List<(string Path, long Bytes, ResidencyClass Class, bool Pinned, DateTime LastAccess)>();
        foreach (string marker in Directory.EnumerateFiles(_root, CompleteMarker, SearchOption.AllDirectories))
        {
            string directory = Path.GetDirectoryName(marker)!;
            if (string.Equals(directory, keepLeaf, PathComparison))
            {
                continue;
            }

            string relative = Path.GetRelativePath(_root, directory).Replace(Path.DirectorySeparatorChar, '/');
            (ResidencyClass residencyClass, bool pinned, DateTime lastAccess) = PolicySnapshot(relative);
            if (lastAccess == DateTime.MinValue)
            {
                // A resident leaf with no recorded policy predates this process's bookkeeping.
                lastAccess = Directory.GetLastWriteTimeUtc(directory);
            }

            long bytes = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Sum(static f => new FileInfo(f).Length);
            leaves.Add((directory, bytes, residencyClass, pinned, lastAccess));
        }

        long total = incoming + leaves.Sum(static leaf => leaf.Bytes);
        if (total <= _budget.HighWatermarkBytes)
        {
            return;
        }

        // Weakest residency first, then least recently used: an artifact a request is serving outlives
        // an opportunistic one even when the opportunistic one was touched more recently.
        leaves.Sort(static (a, b) =>
        {
            int byClass = a.Class.CompareTo(b.Class);
            if (byClass != 0)
            {
                return byClass;
            }

            int byAccess = a.LastAccess.CompareTo(b.LastAccess);
            return byAccess != 0 ? byAccess : string.CompareOrdinal(a.Path, b.Path);
        });

        foreach ((string path, long bytes, _, bool pinned, _) in leaves)
        {
            // Evict DOWN TO the low watermark, so the next arrival does not evict again immediately.
            if (total <= _budget.LowWatermarkBytes)
            {
                break;
            }

            if (pinned)
            {
                // A live lease keeps its file: skip it rather than count a discount that never happened.
                continue;
            }

            // Only a successful delete frees the bytes; a locked directory stays counted and the next
            // candidate is tried.
            if (TryDelete(path))
            {
                total -= bytes;
            }
        }
    }

    private static StringComparison PathComparison
        => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }

            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Eviction is best-effort; a locked or read-only directory is retried on the next
            // hydration. It must never turn a successful, verified hydration into a failure.
            return false;
        }
    }
}
