// <copyright file="HydrationPolicyTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Inspired by munarium-datastore hydrate.rs residency + leases.
// </copyright>

using SharpCoreDB.VectorSearch.Artifacts;
using SharpCoreDB.VectorSearch.Storage;
using Xunit;
using static SharpCoreDB.VectorSearch.Tests.ShardTestData;

namespace SharpCoreDB.VectorSearch.Tests;

/// <summary>
/// M4 — the cache's policy layer: an artifact a request is serving outlives an opportunistic one, a
/// lease stops eviction instead of deleting a file in use, eviction runs down to a low watermark, and a
/// manifest can be verified before the download starts.
/// </summary>
public class HydrationPolicyTests
{
    [Fact]
    public void InvertedWatermarks_AreRefused()
    {
        Assert.Throws<ArgumentException>(() => new CacheBudget(1_000, 2_000));
        Assert.Throws<ArgumentException>(() => new CacheBudget(1_000, 1_000));
        Assert.Throws<ArgumentException>(() => new CacheBudget(0));
    }

    [Fact]
    public void Eviction_PrefersTheWeakestResidencyClass_OverTheOldest()
    {
        using var cacheDir = new TempArtifactStore();
        var cache = new HydrationCache(cacheDir.Dir, new CacheBudget(3_000, 2_400));

        var opportunistic = Key("a1");
        var serving = Key("b2");
        var fresh = Key("c3");

        cache.Hydrate(opportunistic, Components(1_000), ResidencyClass.Opportunistic);
        cache.Hydrate(serving, Components(1_000), ResidencyClass.ServingRequired);
        Assert.Equal(Residency.Resident, cache.StateOf(opportunistic));

        cache.Hydrate(fresh, Components(1_000), ResidencyClass.Opportunistic);

        Assert.Equal(Residency.Absent, cache.StateOf(opportunistic));
        Assert.Equal(Residency.Resident, cache.StateOf(serving));
        Assert.Equal(Residency.Resident, cache.StateOf(fresh));
    }

    [Fact]
    public void ALease_KeepsItsArtifactResident_UntilItIsDisposed()
    {
        using var cacheDir = new TempArtifactStore();
        var cache = new HydrationCache(cacheDir.Dir, new CacheBudget(3_000, 2_400));

        var leased = Key("a1");
        var serving = Key("b2");
        var fresh = Key("c3");

        cache.Hydrate(leased, Components(1_000), ResidencyClass.Opportunistic);
        cache.Hydrate(serving, Components(1_000), ResidencyClass.ServingRequired);

        using (cache.Lease(leased))
        {
            cache.Hydrate(fresh, Components(1_000), ResidencyClass.Opportunistic);

            Assert.Equal(Residency.Resident, cache.StateOf(leased));
            Assert.Equal(Residency.Absent, cache.StateOf(serving));
        }

        cache.Hydrate(Key("d4"), Components(1_000), ResidencyClass.Opportunistic);

        Assert.Equal(Residency.Absent, cache.StateOf(leased));
    }

    [Fact]
    public void ManifestAwareHydrate_VerifiesAndSealsTheArtifact()
    {
        using var store = new TempArtifactStore();
        SealedArtifact sealedArtifact = RebuildArtifact(store.Store);
        var cache = new HydrationCache(Path.Combine(store.Dir, "cache"));

        ResidentArtifact resident = cache.Hydrate(
            store.Store,
            Key(sealedArtifact.ArtifactId, sealedArtifact.IndexVersionId),
            sealedArtifact.ArtifactId);

        Assert.True(Directory.Exists(resident.Path));
        Assert.True(File.Exists(Path.Combine(resident.Path, "COMPLETE")));
        Assert.True(File.Exists(Path.Combine(resident.Path, ArtifactComponentPaths.RecordsBody.Replace('/', Path.DirectorySeparatorChar))));
        Assert.Equal(Residency.Resident, cache.StateOf(Key(sealedArtifact.ArtifactId, sealedArtifact.IndexVersionId)));
    }

    [Fact]
    public void ManifestAwareHydrate_AMissingComponent_IsRefusedWithoutQuarantine()
    {
        using var store = new TempArtifactStore();
        SealedArtifact sealedArtifact = RebuildArtifact(store.Store);
        File.Delete(Path.Combine(store.Dir, "records", "chunks.idx"));
        var cache = new HydrationCache(Path.Combine(store.Dir, "cache"));
        ArtifactCacheKey key = Key(sealedArtifact.ArtifactId, sealedArtifact.IndexVersionId);

        var ex = Assert.Throws<ArtifactException>(
            () => cache.Hydrate(store.Store, key, sealedArtifact.ArtifactId));

        Assert.Equal(ArtifactErrorKind.Integrity, ex.Kind);
        // Absence is not corruption: no byte of that component was checked, so nothing is quarantined.
        Assert.NotEqual(Residency.Quarantined, cache.StateOf(key));
    }

    [Fact]
    public void ManifestAwareHydrate_ATamperedComponent_QuarantinesUntilCleared()
    {
        using var store = new TempArtifactStore();
        SealedArtifact sealedArtifact = RebuildArtifact(store.Store);
        FlipOneByte(store.Store, ArtifactComponentPaths.RecordsBody);
        var cache = new HydrationCache(Path.Combine(store.Dir, "cache"));
        ArtifactCacheKey key = Key(sealedArtifact.ArtifactId, sealedArtifact.IndexVersionId);

        var ex = Assert.Throws<ArtifactException>(
            () => cache.Hydrate(store.Store, key, sealedArtifact.ArtifactId));

        Assert.Equal(ArtifactErrorKind.Integrity, ex.Kind);
        Assert.Equal(Residency.Quarantined, cache.StateOf(key));
        Assert.True(cache.ClearQuarantine(key));
        Assert.NotEqual(Residency.Quarantined, cache.StateOf(key));
    }

    [Fact]
    public void ManifestAwareHydrate_AForeignArtifactId_IsRefused()
    {
        using var store = new TempArtifactStore();
        RebuildArtifact(store.Store);
        var cache = new HydrationCache(Path.Combine(store.Dir, "cache"));
        string foreign = new('a', 64);

        var ex = Assert.Throws<ArtifactException>(
            () => cache.Hydrate(store.Store, Key(foreign), foreign));

        Assert.Equal(ArtifactErrorKind.Integrity, ex.Kind);
    }

    private static ArtifactCacheKey Key(string artifactId, string? version = null)
        => new("dom-1", version ?? "idx2-v1", artifactId);
    private static Func<IReadOnlyList<ComponentBytes>> Components(int size)
    {
        var bytes = new byte[size];
        for (int i = 0; i < size; i++)
        {
            bytes[i] = (byte)(i % 251);
        }

        var component = new ArtifactComponent
        {
            Path = "component.bin",
            BytesLen = bytes.LongLength,
            Sha256 = ArtifactVerifier.Sha256Hex(bytes),
        };

        return () => [new ComponentBytes(component, bytes)];
    }
}
