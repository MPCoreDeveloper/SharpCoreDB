// <copyright file="ConcurrencyTokenTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore.Tests;

using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

/// <summary>
/// Regression tests for issue #1219: [ConcurrencyCheck] columns must produce a concurrency predicate and stale
/// updates must throw DbUpdateConcurrencyException instead of silently overwriting.
/// </summary>
public sealed class ConcurrencyTokenTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"scdb-ef-concurrency-{Guid.NewGuid():N}.scdb");

    [Fact]
    public async Task SaveChanges_WithStaleConcurrencyCheckToken_ThrowsDbUpdateConcurrencyException()
    {
        var options = new DbContextOptionsBuilder<CounterContext>()
            .UseSharpCoreDB($"Data Source={_path};Password=Concurrency123!")
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;

        using (var setup = new CounterContext(options))
        {
            await setup.Database.EnsureCreatedAsync();
            setup.Counters.Add(new Counter { Id = 1, Value = 100, Version = 0 });
            await setup.SaveChangesAsync();
        }

        using var first = new CounterContext(options);
        using var second = new CounterContext(options);
        var firstRow = await first.Counters.SingleAsync();
        var secondRow = await second.Counters.SingleAsync();

        firstRow.Value = 200;
        firstRow.Version++;
        await first.SaveChangesAsync();

        secondRow.Value = 300;
        secondRow.Version++;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());

        using var verify = new CounterContext(options);
        var stored = await verify.Counters.SingleAsync();
        Assert.Equal(200, stored.Value);
        Assert.Equal(1, stored.Version);
    }

    public void Dispose()
    {
        try
        {
            TempFiles.DeleteAll(_path);
        }
        catch (IOException)
        {
            // best-effort cleanup
        }
    }

    private sealed class CounterContext(DbContextOptions<CounterContext> options) : DbContext(options)
    {
        public DbSet<Counter> Counters => Set<Counter>();
    }

    private sealed class Counter
    {
        [Key]
        public int Id { get; set; }

        public int Value { get; set; }

        [ConcurrencyCheck]
        public int Version { get; set; }
    }
}

internal static class TempFiles
{
    public static void DeleteAll(params string[] paths)
    {
        foreach (var path in paths)
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }
}
