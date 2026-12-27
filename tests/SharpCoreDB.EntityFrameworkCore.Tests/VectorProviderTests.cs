// <copyright file="VectorProviderTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore.Tests;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.EntityFrameworkCore;

/// <summary>
/// Issue #946 (spec 014 FR-3): a <c>float[]</c> property maps to the engine's <c>VECTOR</c> column and round-trips on
/// both layouts.
/// </summary>
public sealed class VectorProviderTests : IDisposable
{
    private readonly string _root;

    public VectorProviderTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"scdb-ef946-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }
        catch
        {
            // cleanup best-effort
        }
    }

    private string NewPath(string mode) =>
        Path.Combine(_root, mode == "single-file" ? $"vec_{Guid.NewGuid():N}.scdb" : $"vec_{Guid.NewGuid():N}");

    private static VectorContext CreateContext(string path) => new(
        new DbContextOptionsBuilder<VectorContext>()
            .UseSharpCoreDB($"Data Source={path};Password=Vector123;Cache=Shared")
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);

    [Fact]
    public void FloatArray_Property_Maps_ToTheVectorColumnType()
    {
        using var context = CreateContext(NewPath("directory"));
        var property = context.Model.FindEntityType(typeof(VecDoc))!.FindProperty(nameof(VecDoc.Embedding));
        Assert.NotNull(property);
        Assert.Equal("VECTOR", property!.GetColumnType());
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void HasVectorIndex_CreatesTheHnswIndex_ReportedInInformationSchema(string mode)
    {
        using var context = CreateContext(NewPath(mode));
        context.Database.EnsureCreated();

        var connection = (SharpCoreDB.EntityFrameworkCore.Storage.SharpCoreDBConnection)context.Database.GetDbConnection();
        connection.Open();
        var rows = (System.Collections.IEnumerable)connection.DbInstance!.ExecuteQuery(
            "SELECT * FROM information_schema.indexes WHERE table_name = 'Docs'");
        var found = rows.Cast<System.Collections.Generic.IDictionary<string, object>>()
            .Single(row => (string)row["index_name"] == "IX_Docs_Embedding");
        Assert.Equal("HNSW", found["index_type"]);
        Assert.Equal("Embedding", found["column_name"]);
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void VectorDistance_And_VectorSearch_OrderByTheDistance(string mode)
    {
        string path = NewPath(mode);
        using (var seed = CreateContext(path))
        {
            seed.Database.EnsureCreated();
            seed.Docs.AddRange(
                new VecDoc { Id = 1, Title = "a", Embedding = [1f, 0f, 0f] },
                new VecDoc { Id = 2, Title = "b", Embedding = [0f, 1f, 0f] },
                new VecDoc { Id = 3, Title = "c", Embedding = [0.9f, 0.1f, 0f] });
            seed.SaveChanges();
        }

        using var context = CreateContext(path);
        float[] query = [1f, 0f, 0f];

        var search = context.Docs.VectorSearch(d => d.Embedding, query, 2).WithApproximate().Select(d => d.Id);
        var sql = search.ToQueryString();

        Assert.Contains("VEC_DISTANCE_COSINE", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ORDER BY", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("LIMIT", sql, StringComparison.OrdinalIgnoreCase);
        var ids = search.ToList();
        Assert.Equal(2, ids.Count);
        Assert.Contains(1, ids);

        var manualSql = context.Docs
            .OrderBy(d => SharpCoreDB.EntityFrameworkCore.Query.SharpCoreDBDbFunctionsExtensions.VectorDistance(
                EF.Functions, "cosine", d.Embedding, query))
            .Take(2)
            .Select(d => d.Id)
            .ToQueryString();
        Assert.Contains("VEC_DISTANCE_COSINE", manualSql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void VectorSearch_UnknownMetric_IsRefusedByName()
    {
        using var context = CreateContext(NewPath("directory"));
        context.Database.EnsureCreated();

        var error = Assert.Throws<InvalidOperationException>(() =>
            context.Docs.VectorSearch(d => d.Embedding, [1f, 0f, 0f], 1, "manhattan").ToList());
        Assert.Contains("Unknown vector distance metric", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void VectorProperty_RoundTrips_ThroughTheVectorColumn(string mode)
    {
        string path = NewPath(mode);
        using (var seed = CreateContext(path))
        {
            seed.Database.EnsureCreated();
            seed.Docs.AddRange(
                new VecDoc { Id = 1, Title = "a", Embedding = [0.5f, 0.25f, 0.125f] },
                new VecDoc { Id = 2, Title = "b", Embedding = [-1f, 2f, 0.75f] });
            seed.SaveChanges();
        }

        using var read = CreateContext(path);
        var first = read.Docs.AsNoTracking().Single(d => d.Id == 1);
        Assert.Equal(new[] { 0.5f, 0.25f, 0.125f }, first.Embedding);
        var second = read.Docs.AsNoTracking().Single(d => d.Id == 2);
        Assert.Equal(new[] { -1f, 2f, 0.75f }, second.Embedding);
    }
}

public sealed class VecDoc
{
    public int Id { get; set; }

    public string Title { get; set; } = string.Empty;

    public float[] Embedding { get; set; } = [];
}

public sealed class VectorContext(DbContextOptions<VectorContext> options) : DbContext(options)
{
    public DbSet<VecDoc> Docs => Set<VecDoc>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<VecDoc>(b =>
        {
            b.HasKey(d => d.Id);
            b.Property(d => d.Title);
            b.HasVectorIndex(d => d.Embedding);
        });
    }
}
