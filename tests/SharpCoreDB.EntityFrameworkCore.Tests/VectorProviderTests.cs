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
using SharpCoreDB.EntityFrameworkCore.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;

// Issue #1035: the vector API is experimental (SCDB9105, the provider's counterpart of EF Core 11's EF9105) - this
// suite is the documented opt-in, and pins the diagnostic's shape.
#pragma warning disable SCDB9105

/// <summary>
/// Issue #946 (spec 014 FR-3): a <c>float[]</c> property maps to the engine's <c>VECTOR</c> column and round-trips on
/// both layouts. Issue #1035: the vector property is not loaded by default (EF Core 11's <c>IsAutoLoaded = false</c>)
/// and the API is marked experimental with a named diagnostic.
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
        Assert.Equal([1, 3], ids);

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

        // Issue #1035: the vector property is not loaded by default (EF Core 11's IsAutoLoaded = false), so the
        // round trip projects it explicitly. The key filter is still answered by the database either way.
        using var read = CreateContext(path);
        var first = read.Docs.AsNoTracking().Where(d => d.Id == 1).Select(d => new { d.Id, d.Embedding }).Single();
        Assert.Equal(1, first.Id);
        Assert.Equal(new[] { 0.5f, 0.25f, 0.125f }, first.Embedding);
        var second = read.Docs.AsNoTracking().Where(d => d.Id == 2).Select(d => new { d.Id, d.Embedding }).Single();
        Assert.Equal(new[] { -1f, 2f, 0.75f }, second.Embedding);
    }

    [Fact]
    public void VectorProperty_IsNotAutoLoadedByDefault_AndAnExplicitConfigurationWins()
    {
        using var context = CreateContext(NewPath("directory"));

        var vector = context.Model.FindEntityType(typeof(VecDoc))!.FindProperty(nameof(VecDoc.Embedding))!;
        Assert.False(vector.IsAutoLoaded);

        // A consumer's own configuration is not overwritten by the provider's default.
        var alwaysLoaded = context.Model
            .FindEntityType(typeof(VecDocAlwaysLoaded))!
            .FindProperty(nameof(VecDocAlwaysLoaded.Embedding))!;
        Assert.True(alwaysLoaded.IsAutoLoaded);
    }

    [Fact]
    public void DefaultEntitySelect_OmitsTheVectorColumn_AnExplicitProjectionLoadsIt()
    {
        using var context = CreateContext(NewPath("directory"));
        context.Database.EnsureCreated();

        // The default entity SELECT leaves the VECTOR column out ...
        var entitySql = context.Docs.ToQueryString();
        Assert.DoesNotContain("Embedding", entitySql, StringComparison.Ordinal);
        Assert.Contains("\"Title\"", entitySql, StringComparison.Ordinal);

        // ... while an explicit projection asks for it.
        var projectionSql = context.Docs.Select(d => new { d.Id, d.Embedding }).ToQueryString();
        Assert.Contains("\"Embedding\"", projectionSql, StringComparison.Ordinal);

        // The column stays usable in WHERE — the select list still omits it.
        float[] query = [1f, 0f, 0f];
        var whereSql = context.Docs
            .Where(d => SharpCoreDB.EntityFrameworkCore.Query.SharpCoreDBDbFunctionsExtensions.VectorDistance(
                EF.Functions, "cosine", d.Embedding, query) < 0.5)
            .Select(d => d.Id)
            .ToQueryString();
        var whereSelect = whereSql[..whereSql.IndexOf("FROM", StringComparison.OrdinalIgnoreCase)];
        Assert.DoesNotContain("Embedding", whereSelect, StringComparison.Ordinal);
        Assert.Contains("WHERE", whereSql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("VEC_DISTANCE_COSINE", whereSql, StringComparison.OrdinalIgnoreCase);
        // The distance function reads the column the select list leaves out.
        Assert.Contains(
            "Embedding",
            whereSql[whereSql.IndexOf("WHERE", StringComparison.OrdinalIgnoreCase)..],
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void VectorProperty_IsNotLoadedByADefaultEntityQuery_AndIsByAProjection(string mode)
    {
        string path = NewPath(mode);
        using (var seed = CreateContext(path))
        {
            seed.Database.EnsureCreated();
            seed.Docs.Add(new VecDoc { Id = 1, Title = "a", Embedding = [0.5f, 0.25f, 0.125f] });
            seed.SaveChanges();
        }

        using var read = CreateContext(path);
        var entity = read.Docs.AsNoTracking().Single(d => d.Id == 1);
        Assert.Equal("a", entity.Title);

        // The column never left the table (.NET 11's empty collection initializer still stands on the entity).
        Assert.Empty(entity.Embedding);

        var projected = read.Docs.AsNoTracking().Where(d => d.Id == 1).Select(d => new { d.Id, d.Embedding }).Single();
        Assert.Equal(new[] { 0.5f, 0.25f, 0.125f }, projected.Embedding);
    }

    [Fact]
    public void MigrationsCreateVectorIndexSql_IsAcceptedByTheEngine()
    {
        // Issue #1035: the statement the migrations generator emits for a vector index (item 4) is the one the engine
        // reads — the quoted identifiers of the migrations path included.
        using var context = CreateContext(NewPath("directory"));
        context.Database.EnsureCreated();

        var generator = context.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrationsSqlGenerator>();
        var operation = new Microsoft.EntityFrameworkCore.Migrations.Operations.CreateIndexOperation
        {
            Name = "IX_Docs_Embedding_Migrated",
            Table = "Docs",
            Columns = ["Embedding"],
        };
        operation.AddAnnotation(SharpCoreDBVectorIndexExtensions.VectorIndexAlgorithmAnnotation, "HNSW");
        var commands = generator.Generate([operation], context.Model);
        Assert.Single(commands);
        Assert.StartsWith("CREATE VECTOR INDEX ", commands[0].CommandText, StringComparison.Ordinal);

        var connection =
            (SharpCoreDB.EntityFrameworkCore.Storage.SharpCoreDBConnection)context.Database.GetDbConnection();
        connection.Open();
        connection.DbInstance!.ExecuteSQL(commands[0].CommandText.TrimEnd(';', '\r', '\n'));

        var rows = (System.Collections.IEnumerable)connection.DbInstance.ExecuteQuery(
            "SELECT * FROM information_schema.indexes WHERE table_name = 'Docs'");
        var found = rows.Cast<System.Collections.Generic.IDictionary<string, object>>()
            .Single(row => (string)row["index_name"] == "IX_Docs_Embedding_Migrated");
        Assert.Equal("HNSW", found["index_type"]);
        Assert.Equal("Embedding", found["column_name"]);
    }

    [Fact]
    public void VectorApi_IsMarkedExperimental_WithTheProvidersNamedDiagnostic()
    {
        // Issue #1035: EF Core 11 marks its SQL Server vector API experimental (EF9105); the provider's vector API
        // carries the same opt-in contract under its own id, so a consumer gets a named warning and a named opt-in.
        Assert.Equal("SCDB9105", SharpCoreDBDiagnostics.ExperimentalVectorApi);

        AssertExperimental(typeof(SharpCoreDBVectorIndexExtensions)
            .GetMethod(nameof(SharpCoreDBVectorIndexExtensions.HasVectorIndex))!);
        AssertExperimental(typeof(SharpCoreDBVectorSearchExtensions)
            .GetMethod(nameof(SharpCoreDBVectorSearchExtensions.VectorSearch))!);
        AssertExperimental(typeof(SharpCoreDBVectorSearchExtensions)
            .GetMethod(nameof(SharpCoreDBVectorSearchExtensions.WithApproximate))!);
        AssertExperimental(typeof(SharpCoreDB.EntityFrameworkCore.Query.SharpCoreDBDbFunctionsExtensions)
            .GetMethod(
                nameof(SharpCoreDB.EntityFrameworkCore.Query.SharpCoreDBDbFunctionsExtensions.VectorDistance),
                [typeof(DbFunctions), typeof(string), typeof(float[]), typeof(float[])])!);
        AssertExperimental(typeof(SharpCoreDB.EntityFrameworkCore.Storage.FloatArrayVectorTypeMapping));

        static void AssertExperimental(MemberInfo member)
        {
            // [Experimental] reaches a member either directly or through its declaring type, the way the compiler
            // reports it: the attribute is not inherited from a type onto its members by reflection.
            var attribute = member.GetCustomAttribute<ExperimentalAttribute>()
                ?? member.DeclaringType?.GetCustomAttribute<ExperimentalAttribute>();
            Assert.NotNull(attribute);
            Assert.Equal(SharpCoreDBDiagnostics.ExperimentalVectorApi, attribute!.DiagnosticId);
        }
    }
}

public sealed class VecDoc
{
    public int Id { get; set; }

    public string Title { get; set; } = string.Empty;

    public float[] Embedding { get; set; } = [];
}

/// <summary>
/// Issue #1035: the same vector entity with the property's auto-load switched back on explicitly — a consumer's own
/// <c>IsAutoLoaded</c> configuration wins over the provider's default.
/// </summary>
public sealed class VecDocAlwaysLoaded
{
    public int Id { get; set; }

    public float[] Embedding { get; set; } = [];
}

public sealed class VectorContext(DbContextOptions<VectorContext> options) : DbContext(options)
{
    public DbSet<VecDoc> Docs => Set<VecDoc>();

    public DbSet<VecDocAlwaysLoaded> AlwaysLoadedDocs => Set<VecDocAlwaysLoaded>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<VecDoc>(b =>
        {
            b.HasKey(d => d.Id);
            b.Property(d => d.Title);
            b.HasVectorIndex(d => d.Embedding);
        });

        modelBuilder.Entity<VecDocAlwaysLoaded>(b =>
        {
            b.HasKey(d => d.Id);
            b.Property(d => d.Embedding).Metadata.IsAutoLoaded = true;
        });
    }
}
