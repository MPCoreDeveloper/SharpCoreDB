// <copyright file="VectorSearchIntegrationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Graph;

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Graph.Advanced.GraphRAG;
using Xunit;

/// <summary>
/// Issue #984 (outside review §3.1): bringing the Graph.Advanced suite into CI exposed that the GraphRAG embedding
/// table declared its index with a spelling the engine never honoured — <c>CREATE INDEX … WITH (index_type='hnsw',
/// m=16, ef_construction=200)</c> — which the unknown-option refusal of #934 turns into an error. The table now
/// declares <c>CREATE VECTOR INDEX … USING HNSW</c>. This test pins that declaration from the suite the coverage job
/// measures (the Graph.Advanced suite is not one of them).
/// </summary>
public sealed class VectorSearchIntegrationTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly Database _database;
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"SCDB_GraphRagVector_{Guid.NewGuid():N}");

    public VectorSearchIntegrationTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _provider = services.BuildServiceProvider();
        _database = new Database(_provider, _path, "pw", isReadOnly: false);
    }

    public void Dispose()
    {
        try
        {
            _database.Dispose();
        }
        catch (Exception)
        {
            // a database that is already closed is not a test failure
        }

        _provider.Dispose();
        try
        {
            if (Directory.Exists(_path))
            {
                Directory.Delete(_path, true);
            }
        }
        catch (IOException)
        {
            // best-effort cleanup of a temp directory
        }
    }

    [Fact]
    public async Task CreateEmbeddingTableAsync_DeclaresTheHnswVectorIndex()
    {
        await VectorSearchIntegration.CreateEmbeddingTableAsync(_database, "rag_embeddings", 128);

        List<Dictionary<string, object>> rows = _database.ExecuteQuery(
            "SELECT index_name, index_type FROM information_schema.indexes " +
            "WHERE index_name = 'idx_rag_embeddings_embedding'");

        var row = Assert.Single(rows);
        Assert.Equal("HNSW", Convert.ToString(row["index_type"]));
    }
}
