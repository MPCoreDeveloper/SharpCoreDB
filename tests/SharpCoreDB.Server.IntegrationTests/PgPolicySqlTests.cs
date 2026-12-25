// <copyright file="PgPolicySqlTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using SharpCoreDB.Server.Core;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Issue #916, the SQL surface of row-level security: which statements are CREATE POLICY / DROP POLICY /
/// ALTER TABLE … ENABLE|DISABLE ROW LEVEL SECURITY, which predicate shapes the discriminator-column bridge accepts,
/// and what is refused (as unsupported, with a message) versus what is left to the engine.
/// </summary>
public sealed class PgPolicySqlTests
{
    [Theory]
    [InlineData("CREATE POLICY tenant_isolation ON orders USING (tenant_id = current_tenant())", nameof(PgPolicyCommand.CreatePolicy), "tenant_isolation", "orders", "tenant_id")]
    [InlineData("create policy p on Orders using (Tenant_ID = current_tenant())", nameof(PgPolicyCommand.CreatePolicy), "p", "orders", "tenant_id")]
    [InlineData("CREATE POLICY p ON public.orders USING (tenant_id = current_setting('app.tenant'))", nameof(PgPolicyCommand.CreatePolicy), "p", "orders", "tenant_id")]
    [InlineData("CREATE POLICY p ON orders USING (tenant_id = current_tenant()) WITH CHECK (tenant_id = current_tenant())", nameof(PgPolicyCommand.CreatePolicy), "p", "orders", "tenant_id")]
    [InlineData("CREATE POLICY \"P\" ON \"Orders\" USING (\"TenantId\" = current_tenant())", nameof(PgPolicyCommand.CreatePolicy), "P", "Orders", "TenantId")]
    [InlineData("DROP POLICY tenant_isolation ON orders", nameof(PgPolicyCommand.DropPolicy), "tenant_isolation", "orders", "")]
    [InlineData("ALTER TABLE orders ENABLE ROW LEVEL SECURITY", nameof(PgPolicyCommand.EnableRowSecurity), "", "orders", "")]
    [InlineData("alter table public.orders disable row level security;", nameof(PgPolicyCommand.DisableRowSecurity), "", "orders", "")]
    public void TryParse_RecognisesTheStatements(string sql, string command, string policyName, string table, string column)
    {
        Assert.True(PgPolicySql.TryParse(sql, out var call));

        Assert.Equal(Enum.Parse<PgPolicyCommand>(command), call.Command);
        Assert.True(call.IsSupported);
        Assert.Equal(policyName, call.PolicyName);
        Assert.Equal(table, call.TableName);
        Assert.Equal(column, call.DiscriminatorColumn);
    }

    [Theory]
    [InlineData("CREATE POLICY p ON orders USING (tenant_id = 5)")]
    [InlineData("CREATE POLICY p ON orders USING (tenant_id = current_user)")]
    [InlineData("CREATE POLICY p ON orders USING (tenant_id = current_tenant() OR 1 = 1)")]
    [InlineData("CREATE POLICY p ON orders USING (tenant_id = current_setting('app.other'))")]
    [InlineData("CREATE POLICY p ON orders USING tenant_id = current_tenant()")]
    [InlineData("CREATE POLICY p ON orders")]
    [InlineData("CREATE POLICY p ON orders FOR SELECT USING (tenant_id = current_tenant())")]
    [InlineData("CREATE POLICY p ON orders USING (tenant_id = current_tenant()) WITH CHECK (other = current_tenant())")]
    [InlineData("DROP POLICY p ON orders CASCADE")]
    [InlineData("ALTER TABLE orders ENABLE ROW LEVEL SECURITY FORCE")]
    [InlineData("CREATE POLICY")]
    public void TryParse_RefusesShapesOutsideTheBridge_WithAMessage(string sql)
    {
        Assert.True(PgPolicySql.TryParse(sql, out var call));

        Assert.Equal(PgPolicyCommand.Unsupported, call.Command);
        Assert.False(call.IsSupported);
        Assert.False(string.IsNullOrWhiteSpace(call.ErrorMessage));
    }

    [Theory]
    [InlineData("SELECT 1")]
    [InlineData("CREATE TABLE t (id INTEGER)")]
    [InlineData("DROP TABLE t")]
    [InlineData("ALTER TABLE orders ADD COLUMN x INTEGER")]
    [InlineData("ALTER TABLE orders ENABLE TRIGGER")]
    [InlineData("")]
    public void TryParse_LeavesEverythingElseToTheEngine(string sql)
    {
        Assert.False(PgPolicySql.TryParse(sql, out _));
    }
}
