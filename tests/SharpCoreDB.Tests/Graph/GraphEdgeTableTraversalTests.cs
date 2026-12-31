// <copyright file="GraphEdgeTableTraversalTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests.Graph;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Graph;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Regression tests for issue #1181: edge-table traversal ignored edges stored in a separate source/target table.
/// </summary>
public sealed class GraphEdgeTableTraversalTests
{
    [Theory]
    [InlineData(1L, new long[] { 1, 2, 3, 4, 5, 6 })]
    [InlineData(4L, new long[] { 4, 5, 6 })]
    [InlineData(6L, new long[] { 6 })]
    public async Task TraverseUsingEdgeTable_Bfs_VisitsAllReachableNodes(long start, long[] expected)
    {
        await using var fixture = await EdgeTableFixture.CreateAsync();

        var result = fixture.Engine.TraverseUsingEdgeTable(
            fixture.Nodes, fixture.Edges, start, 5, GraphTraversalStrategy.Bfs);

        Assert.Equal(expected.Order(), result.Order());
    }

    [Theory]
    [InlineData(1L, new long[] { 1, 2, 3, 4, 5, 6 })]
    [InlineData(4L, new long[] { 4, 5, 6 })]
    [InlineData(6L, new long[] { 6 })]
    public async Task TraverseUsingEdgeTable_Dfs_VisitsAllReachableNodes(long start, long[] expected)
    {
        await using var fixture = await EdgeTableFixture.CreateAsync();

        var result = fixture.Engine.TraverseUsingEdgeTable(
            fixture.Nodes, fixture.Edges, start, 5, GraphTraversalStrategy.Dfs);

        Assert.Equal(expected.Order(), result.Order());
    }

    private sealed class EdgeTableFixture : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly Database _database;
        private readonly string _directory;

        private EdgeTableFixture(ServiceProvider provider, Database database, string directory, ITable nodes, ITable edges)
        {
            _provider = provider;
            _database = database;
            _directory = directory;
            Nodes = nodes;
            Edges = edges;
            Engine = new GraphTraversalEngine(new GraphSearchOptions());
        }

        public GraphTraversalEngine Engine { get; }

        public ITable Nodes { get; }

        public ITable Edges { get; }

        public static Task<EdgeTableFixture> CreateAsync()
        {
            var services = new ServiceCollection();
            services.AddSharpCoreDB();
            var provider = services.BuildServiceProvider();
            var directory = Path.Combine(Path.GetTempPath(), $"graph-edge-bfs-{Guid.NewGuid():N}");
            var database = new Database(provider, directory, "pw123");

            database.ExecuteSQL("CREATE TABLE nodes (id INTEGER PRIMARY KEY, name TEXT)");
            database.ExecuteSQL("CREATE TABLE edges (id INTEGER PRIMARY KEY, source INTEGER, target INTEGER)");
            for (long i = 1; i <= 6; i++)
            {
                database.Insert("nodes", new Dictionary<string, object> { ["id"] = i, ["name"] = "n" + i });
            }

            foreach (var (source, target) in new (long, long)[] { (1, 2), (1, 3), (2, 4), (3, 4), (4, 5), (5, 6) })
            {
                database.Insert("edges", new Dictionary<string, object> { ["source"] = source, ["target"] = target });
            }

            database.TryGetTable("nodes", out var nodes);
            database.TryGetTable("edges", out var edges);
            return Task.FromResult(new EdgeTableFixture(provider, database, directory, nodes!, edges!));
        }

        public async ValueTask DisposeAsync()
        {
            await _database.DisposeAsync();
            _provider.Dispose();
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
    }
}
