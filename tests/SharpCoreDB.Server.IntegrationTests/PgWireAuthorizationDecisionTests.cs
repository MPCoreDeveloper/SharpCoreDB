// <copyright file="PgWireAuthorizationDecisionTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SharpCoreDB.Server.Core;
using SharpCoreDB.Server.Core.Security;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>Focused tests for canonical grant and fail-closed authorizer decisions.</summary>
public sealed class PgWireAuthorizationDecisionTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();

    public async ValueTask InitializeAsync() => await _fixture.InitializeAsync();

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public async Task AuthorizeSessionOperationAsync_GrantlessRoleGovernedPrincipal_Allows()
    {
        var allowed = await _fixture.AuthorizationService!.AuthorizeSessionOperationAsync(
            "default", "testdb", "reader", DatabasePermission.Select, CancellationToken.None);

        Assert.True(allowed);
    }

    [Fact]
    public async Task AuthorizeSessionOperationAsync_ActiveGrantForOtherDatabase_DeniesTarget()
    {
        _ = await _fixture.GrantsRepository!.GrantPermissionAsync(
            "default", "master", "reader", DatabasePermission.Connect,
            cancellationToken: CancellationToken.None);

        var allowed = await _fixture.AuthorizationService!.AuthorizeSessionOperationAsync(
            "default", "testdb", "reader", DatabasePermission.Connect, CancellationToken.None);

        Assert.False(allowed);
    }

    [Fact]
    public async Task AuthorizeAsync_MissingAuthenticatedPrincipal_DeniesWith42501()
    {
        var database = _fixture.DatabaseRegistry!.GetDatabase("testdb")!;
        var session = new ClientSession(
            "missing-principal", database, "reader", "127.0.0.1", DateTimeOffset.UtcNow,
            DatabaseRole.Reader, "default");
        var authorizer = new PgWireStatementAuthorizer(
            _fixture.GetRequiredService<TenantAuthorizationPolicyService>(),
            _fixture.AuthorizationService,
            _fixture.GetRequiredService<ILogger<PgWireStatementAuthorizer>>());
        var classification = PgWireStatementClassifier.Classify("SELECT 1");

        var decision = await authorizer.AuthorizeAsync(session, classification, "SimpleQuery", CancellationToken.None);

        Assert.False(decision.IsAllowed);
        Assert.Equal("42501", decision.ErrorCode);
    }
}
