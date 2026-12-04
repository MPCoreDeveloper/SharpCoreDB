// <copyright file="GrpcAuthorizationInterceptorTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using Grpc.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using SharpCoreDB.Server.Core;
using SharpCoreDB.Server.Core.Grpc;
using SharpCoreDB.Server.Core.Observability;
using SharpCoreDB.Server.Core.Security;
using SharpCoreDB.Server.Protocol;
using HealthStatus = SharpCoreDB.Server.Protocol.HealthStatus;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Tests for <see cref="GrpcAuthorizationInterceptor"/> method resolution and credential enforcement.
/// <para>
/// Issue #550 (2026-12-04): the interceptor's public-method list held
/// <c>sharpcoredb.DatabaseService/Connect</c> while the proto package is <c>sharpcoredb.v1</c>, so the wire
/// method <c>/sharpcoredb.v1.DatabaseService/Connect</c> never matched, <c>IsPublicMethod</c> answered false
/// and every <c>SharpCoreDBConnection.OpenAsync()</c> failed with <c>Unauthenticated</c> before the handler
/// could check the UserName/Password in the request. The RBAC map carried the same version-less keys, which
/// turned every write RPC into an unknown (= public) method. Both now resolve through
/// <see cref="GrpcMethodName"/>; the facts below pin the wire form, the public set and the RBAC outcome.
/// </para>
/// </summary>
public sealed class GrpcAuthorizationInterceptorTests : IClassFixture<TestServerFixture>
{
    private const string ConnectMethod = "/sharpcoredb.v1.DatabaseService/Connect";
    private const string HealthCheckMethod = "/sharpcoredb.v1.DatabaseService/HealthCheck";
    private const string ExecuteQueryMethod = "/sharpcoredb.v1.DatabaseService/ExecuteQuery";
    private const string ExecuteNonQueryMethod = "/sharpcoredb.v1.DatabaseService/ExecuteNonQuery";

    private readonly TestServerFixture _fixture;
    private readonly GrpcAuthorizationInterceptor _interceptor;

    public GrpcAuthorizationInterceptorTests(TestServerFixture fixture)
    {
        _fixture = fixture;
        _interceptor = CreateInterceptor();
    }

    [Fact]
    public async Task UnaryServerHandler_ConnectOnTheWireMethod_IsReachableWithoutCredentials()
    {
        // The reporter's call: SharpCoreDB.Client sends ConnectRequest with UserName/Password and no bearer
        // metadata. Before the fix this threw Unauthenticated with
        // "Authorization required (JWT bearer token or client certificate)".
        var response = await _interceptor.UnaryServerHandler(
            new ConnectRequest { DatabaseName = "testdb", UserName = "admin", Password = "admin123" },
            TestServerCallContext.Create(method: ConnectMethod),
            (request, _) => Task.FromResult(new ConnectResponse { SessionId = request.UserName }));

        Assert.Equal("admin", response.SessionId);
    }

    [Fact]
    public async Task UnaryServerHandler_HealthCheckOnTheWireMethod_IsReachableWithoutCredentials()
    {
        var response = await _interceptor.UnaryServerHandler(
            new HealthCheckRequest(),
            TestServerCallContext.Create(method: HealthCheckMethod),
            (_, _) => Task.FromResult(new HealthCheckResponse { Status = HealthStatus.Healthy }));

        Assert.Equal(HealthStatus.Healthy, response.Status);
    }

    [Fact]
    public async Task UnaryServerHandler_ExecuteQueryWithoutCredentials_ThrowsUnauthenticated()
    {
        // The public set must stay exactly two methods: opening Connect must not open the data path.
        var exception = await Assert.ThrowsAsync<RpcException>(() => _interceptor.UnaryServerHandler(
            new QueryRequest { Sql = "SELECT 1" },
            TestServerCallContext.Create(method: ExecuteQueryMethod),
            (_, _) => Task.FromResult(new QueryResponse())));

        Assert.Equal(StatusCode.Unauthenticated, exception.StatusCode);
    }

    [Fact]
    public async Task UnaryServerHandler_ExecuteQueryWithAdminToken_ReachesTheHandler_ForAUserWithoutGrants()
    {
        // A role-governed user (the shipped configuration's admin owns no database grants) must not be denied
        // by the grants layer: SessionManager enforces grants only for principals that have at least one, and
        // the interceptor has to apply the same rule or every authenticated call fails with
        // "Database grant denied" as soon as the method names resolve. The session id makes the interceptor
        // run the tenant/grants path, which is where the denial used to happen.
        var sessionId = await _fixture.CreateSessionAsync("testdb");
        var token = _fixture.TokenService!.GenerateToken("admin", sessionId, "admin");

        var response = await _interceptor.UnaryServerHandler(
            new QueryRequest { SessionId = sessionId, Sql = "SELECT 1" },
            CreateContextWithBearer(ExecuteQueryMethod, token),
            (_, _) => Task.FromResult(new QueryResponse { RowsAffected = 1 }));

        Assert.Equal(1, response.RowsAffected);
    }

    [Fact]
    public async Task UnaryServerHandler_ExecuteNonQueryWithReaderToken_ThrowsPermissionDeniedFromRbac()
    {
        // Reader may read and may not write. Before the fix the RBAC map never matched the wire method, so
        // this fell through as "public" and the write was authorised by nothing but the session.
        var sessionId = await _fixture.CreateSessionAsync("testdb");
        var token = _fixture.TokenService!.GenerateToken("reader", sessionId, "reader");

        var exception = await Assert.ThrowsAsync<RpcException>(() => _interceptor.UnaryServerHandler(
            new NonQueryRequest { SessionId = sessionId, Sql = "INSERT INTO t VALUES (1)" },
            CreateContextWithBearer(ExecuteNonQueryMethod, token),
            (_, _) => Task.FromResult(new NonQueryResponse { RowsAffected = 1 })));

        Assert.Equal(StatusCode.PermissionDenied, exception.StatusCode);
        Assert.Contains("Insufficient permissions", exception.Status.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UnaryServerHandler_ExecuteNonQueryWithWriterToken_ReachesTheHandler()
    {
        var sessionId = await _fixture.CreateSessionAsync("testdb");
        var token = _fixture.TokenService!.GenerateToken("writer", sessionId, "writer");

        var response = await _interceptor.UnaryServerHandler(
            new NonQueryRequest { SessionId = sessionId, Sql = "INSERT INTO t VALUES (1)" },
            CreateContextWithBearer(ExecuteNonQueryMethod, token),
            (_, _) => Task.FromResult(new NonQueryResponse { RowsAffected = 1 }));

        Assert.Equal(1, response.RowsAffected);
    }

    private static TestServerCallContext CreateContextWithBearer(string method, string token) =>
        TestServerCallContext.Create(
            method: method,
            requestHeaders: [new KeyValuePair<string, string>("authorization", $"Bearer {token}")]);

    private GrpcAuthorizationInterceptor CreateInterceptor()
    {
        var masterDatabase = _fixture.DatabaseRegistry!.GetDatabase("master")
            ?? throw new InvalidOperationException("The fixture must host a 'master' database.");

        // The grant store deliberately has no schema: GetPrincipalGrantsAsync returns nothing, which is the
        // "role-governed user" case the shipped configuration describes.
        var grantsRepository = new DatabaseGrantsRepository(
            masterDatabase,
            _fixture.GetRequiredService<TenantSecurityAuditService>(),
            NullLogger<DatabaseGrantsRepository>.Instance);

        return new GrpcAuthorizationInterceptor(
            _fixture.TokenService!,
            _fixture.GetRequiredService<RbacService>(),
            _fixture.GetRequiredService<CertificateAuthenticationService>(),
            _fixture.GetRequiredService<TenantAuthorizationPolicyService>(),
            _fixture.SessionManager!,
            new TestHttpContextAccessor(),
            NullLogger<GrpcAuthorizationInterceptor>.Instance,
            new DatabaseAuthorizationService(grantsRepository, NullLogger<DatabaseAuthorizationService>.Instance));
    }

    private sealed class TestHttpContextAccessor : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; }
    }
}
