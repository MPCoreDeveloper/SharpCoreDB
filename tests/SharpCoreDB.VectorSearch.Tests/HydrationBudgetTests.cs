// <copyright file="HydrationBudgetTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Cases ported from munarium-datastore hydrate.rs.
// </copyright>

using SharpCoreDB.VectorSearch.Artifacts;
using SharpCoreDB.VectorSearch.Storage;
using Xunit;

namespace SharpCoreDB.VectorSearch.Tests;

/// <summary>
/// The cache budget must measure what is actually on disk after a hydration, and must never make
/// the artifact it just hydrated its own eviction victim.
/// </summary>
public class HydrationBudgetTests
{
    private static ArtifactComponent Component(byte[] bytes)
        => new()
        {
            Path = "records/chunks.bin",
            BytesLen = bytes.Length,
            Sha256 = ArtifactVerifier.Sha256Hex(bytes),
            Purpose = ArtifactComponentPurpose.Records,
        };

    [Fact]
    public void Hydrate_TwoArtifactsWithinBudget_KeepsBoth()
    {
        string root = TempDir();
        try
        {
            // Each artifact is 1,000 bytes plus a small COMPLETE marker; together they fit.
            var cache = new HydrationCache(root, new CacheBudget(2_500));
            var first = new ArtifactCacheKey("dom", "idx2-v1", "first0000001");
            var second = new ArtifactCacheKey("dom", "idx2-v1", "second000002");
            byte[] payload = new byte[1_000];
            ArtifactComponent component = Component(payload);

            cache.Hydrate(first, () => [new ComponentBytes(component, payload)]);
            cache.Hydrate(second, () => [new ComponentBytes(component, payload)]);

            Assert.Equal(Residency.Resident, cache.StateOf(first));
            Assert.Equal(Residency.Resident, cache.StateOf(second));
        }
        finally
        {
            Delete(root);
        }
    }

    [Fact]
    public void Hydrate_ArtifactLargerThanBudget_IsNotEvictedByItsOwnHydration()
    {
        string root = TempDir();
        try
        {
            // A single artifact cannot fit under the high watermark. It is still the artifact the
            // caller asked for and has been verified, so it is admitted rather than deleted and
            // handed back as a path that no longer exists.
            var cache = new HydrationCache(root, new CacheBudget(500));
            var key = new ArtifactCacheKey("dom", "idx2-v1", "oversized001");
            byte[] payload = new byte[1_000];
            ArtifactComponent component = Component(payload);

            ResidentArtifact resident = cache.Hydrate(key, () => [new ComponentBytes(component, payload)]);

            Assert.True(File.Exists(Path.Combine(resident.Path, HydrationCache.CompleteMarker)));
            Assert.Equal(Residency.Resident, cache.StateOf(key));
        }
        finally
        {
            Delete(root);
        }
    }

    private static string TempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "scdb-hydrate-budget-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Delete(string dir)
    {
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
