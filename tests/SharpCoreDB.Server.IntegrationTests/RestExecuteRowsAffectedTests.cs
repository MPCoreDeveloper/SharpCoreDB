// <copyright file="RestExecuteRowsAffectedTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

extern alias RestHost;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using RestHost::SharpCoreDB.Server;
using SharpCoreDB.Server.Core.Observability;
using SharpCoreDB.Server.Core.Security;
using SharpCoreDB.Server.Core.Tenancy;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// <c>POST /api/v1/execute</c> reports the rows its statement changed, as the gRPC <c>ExecuteNonQuery</c> and the
/// ADO.NET provider do (the engine's <c>GetLastChanges</c>). It answered <c>RowsAffected = 0</c> whatever the statement
/// changed. The controller is constructed directly with the fixture's services, as an authenticated admin.
/// </summary>
public sealed class RestExecuteRowsAffectedTests(TestServerFixture fixture) : IClassFixture<TestServerFixture>
{
    private readonly TestServerFixture _fixture = fixture;

    [Fact]
    public async Task ExecuteNonQueryAsync_DataChanges_ReportsTheRowsEachChanged()
    {
        var controller = CreateController();
        await RowsAffectedAsync(controller, "CREATE TABLE IF NOT EXISTS rest_rows_affected (id INTEGER, note TEXT)");
        await RowsAffectedAsync(controller, "DELETE FROM rest_rows_affected");

        int[] counts =
        [
            await RowsAffectedAsync(controller, "INSERT INTO rest_rows_affected VALUES (1, 'a')"),
            await RowsAffectedAsync(controller, "INSERT INTO rest_rows_affected VALUES (2, 'b')"),
            await RowsAffectedAsync(controller, "INSERT INTO rest_rows_affected VALUES (3, 'b')"),
            await RowsAffectedAsync(controller, "UPDATE rest_rows_affected SET note = 'c' WHERE note = 'b'"),
            await RowsAffectedAsync(controller, "UPDATE rest_rows_affected SET note = 'd' WHERE id = 99"),
            await RowsAffectedAsync(controller, "DELETE FROM rest_rows_affected WHERE id = 1"),
        ];

        Assert.Equal([1, 1, 1, 2, 0, 1], counts);
    }

    private DatabaseController CreateController()
    {
        var principal = _fixture.GetRequiredService<UserAuthenticationService>().CreatePrincipalForUser("admin")
            ?? throw new InvalidOperationException("The fixture has no admin user.");

        return new DatabaseController(
            _fixture.DatabaseRegistry!,
            _fixture.SessionManager!,
            _fixture.GetRequiredService<UserAuthenticationService>(),
            _fixture.GetRequiredService<TenantAccessAuditStore>(),
            _fixture.GetRequiredService<TenantSecurityAuditStore>(),
            _fixture.GetRequiredService<TenantAuthorizationPolicyService>(),
            _fixture.GetRequiredService<TenantQuotaEnforcementService>(),
            _fixture.GetMetricsCollector(),
            _fixture.GetHealthCheckService(),
            new StartupState(),
            NullLogger<DatabaseController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = principal,
                    Request = { Path = "/api/v1/execute" },
                },
            },
        };
    }

    private static async Task<int> RowsAffectedAsync(DatabaseController controller, string sql)
    {
        var result = await controller.ExecuteNonQueryAsync(
            new ExecuteRequest { Sql = sql, Database = "testdb" },
            TestContext.Current.CancellationToken);
        var ok = Assert.IsType<OkObjectResult>(result);
        return Assert.IsType<ExecuteResponse>(ok.Value).RowsAffected;
    }
}
