// <copyright file="DiskAnnParameterCopyTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Vector;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using SharpCoreDB.VectorSearch;
using Xunit;

/// <summary>
/// Issue #960 — a logical copy replays every declared definition as DDL, so a DISKANN parameter list has to travel
/// with it: a copy that recreated <c>CREATE VECTOR INDEX … USING DISKANN</c> without the knobs would describe a
/// different index than the source (the same defect the covering index's INCLUDE list had).
/// </summary>
public sealed class DiskAnnParameterCopyTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly ServiceProvider _provider;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_DiskAnnCopy_{Guid.NewGuid():N}");

    /// <summary>Registers vector support exactly as a host application would.</summary>
    public DiskAnnParameterCopyTests()
    {
        Directory.CreateDirectory(_root);

        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        services.AddVectorSupport();

        _provider = services.BuildServiceProvider();
        _factory = _provider.GetRequiredService<DatabaseFactory>();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _provider.Dispose();

        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of a temp directory.
        }
    }

    public static TheoryData<string> Modes => new() { "directory", "single-file" };

    [Theory]
    [MemberData(nameof(Modes))]
    public void LogicalCopy_PreservesTheDiskAnnParameters(string mode)
    {
        var sourcePath = NewPath(mode, "copy_source");
        var targetPath = NewPath(mode, "copy_target");

        var first = _factory.Create(sourcePath, "pw");
        try
        {
            Seed(first);
            first.ExecuteSQL(
                "CREATE VECTOR INDEX vx_docs_embedding ON docs(embedding) " +
                "USING DISKANN(max_neighbors = 64, query_list_size = 200)");
            first.Flush();
        }
        finally
        {
            (first as IDisposable)?.Dispose();
        }

        var source = _factory.Create(sourcePath, "pw");
        var target = _factory.Create(targetPath, "pw");
        try
        {
            LogicalDatabaseCopy.Copy(source, target);
            target.Flush();
        }
        finally
        {
            (target as IDisposable)?.Dispose();
            (source as IDisposable)?.Dispose();
        }

        var reopened = _factory.Create(targetPath, "pw");
        try
        {
            Assert.True(reopened.TryGetTable("docs", out var table));
            var definition = Assert.Single(table.RegisteredIndexDefinitions);
            Assert.Equal("DISKANN", definition.Algorithm);
            Assert.NotNull(definition.Parameters);
            Assert.Equal("64", definition.Parameters!["max_neighbors"]);
            Assert.Equal("200", definition.Parameters["query_list_size"]);
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    private string NewPath(string mode, string stem)
    {
        var file = $"{stem}_{Guid.NewGuid():N}";
        return mode == "single-file" ? Path.Combine(_root, file + ".scdb") : Path.Combine(_root, file);
    }

    private static void Seed(IDatabase database)
    {
        database.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, embedding VECTOR(4))");
        database.ExecuteSQL("INSERT INTO docs (id, embedding) VALUES (1, [1,0,0,0])");
        database.ExecuteSQL("INSERT INTO docs (id, embedding) VALUES (2, [0.8,0.6,0,0])");
        database.ExecuteSQL("INSERT INTO docs (id, embedding) VALUES (3, [0,1,0,0])");
    }
}
