// <copyright file="PredicateWrapperTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Issue #613: the server-side read-through overlay needs the engine's WHERE evaluator through a public,
/// mode-agnostic entry point. This pins <c>MatchesPredicate</c> against the hosted table for whichever concrete type
/// backs the fixture (directory <c>Table</c> or single-file <c>SingleFileTable</c>).
/// </summary>
public sealed class PredicateWrapperTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();

    public async ValueTask InitializeAsync()
    {
        await _fixture.InitializeAsync();
        await _fixture.ExecuteSetupSqlAsync("CREATE TABLE IF NOT EXISTS pred (id INTEGER, label TEXT)");
    }

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public void MatchesPredicate_EvaluatesWhereForTheHostedTableMode()
    {
        var database = _fixture.DatabaseRegistry!.GetDatabase("testdb")!.Database;
        Assert.True(database.TryGetTable("pred", out var table), "the pred table should exist");

        var row = new Dictionary<string, object> { ["id"] = 1L, ["label"] = "x" };

        var matchesMatch = Evaluate(table, row, "id = 1");
        var matchesMiss = Evaluate(table, row, "id = 2");

        Assert.NotNull(matchesMatch);
        Assert.True(matchesMatch);
        Assert.False(matchesMiss);

        // A null/empty predicate matches every row.
        Assert.True(Evaluate(table, row, where: null));
    }

    private static bool? Evaluate(SharpCoreDB.Interfaces.ITable table, Dictionary<string, object> row, string? where) =>
        table switch
        {
            SharpCoreDB.DataStructures.Table typed => typed.MatchesPredicate(row, where),
            SharpCoreDB.SingleFileTable typed => typed.MatchesPredicate(row, where),
            _ => null,
        };
}
