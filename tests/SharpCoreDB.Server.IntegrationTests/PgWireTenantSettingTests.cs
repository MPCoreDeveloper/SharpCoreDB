// <copyright file="PgWireTenantSettingTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using SharpCoreDB.Server.Core;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Issue #916, the session tenant setting: <c>SET app.tenant = 'acme'</c> stores the dotted custom setting the
/// row-level policy reads — the SET parser joins a dotted name back together — <c>SET LOCAL</c> carries it for the
/// transaction only, and the transaction's end restores what was there before (nothing, for a custom setting).
/// </summary>
public sealed class PgWireTenantSettingTests
{
    [Fact]
    public void SetAppTenant_StoresTheCustomSetting()
    {
        var settings = new PgWireSessionSettings();
        Assert.Null(settings.GetValue("app.tenant"));

        Assert.True(settings.TryRun("SET app.tenant = 'acme'", inTransaction: false, inBlock: false, out var outcome));

        Assert.Null(outcome.ErrorCode);
        Assert.Equal("acme", settings.GetValue("app.tenant"));
    }

    [Fact]
    public void SetAppTenant_ToSyntax_StoresItToo()
    {
        var settings = new PgWireSessionSettings();

        Assert.True(settings.TryRun("SET app.tenant TO 'globex'", inTransaction: false, inBlock: false, out var outcome));

        Assert.Null(outcome.ErrorCode);
        Assert.Equal("globex", settings.GetValue("app.tenant"));
    }

    [Fact]
    public void SetLocalAppTenant_LastsUntilTheTransactionEnds_ThenIsGoneAgain()
    {
        var settings = new PgWireSessionSettings();

        Assert.True(settings.TryRun("SET LOCAL app.tenant = 'acme'", inTransaction: true, inBlock: true, out var inside));
        Assert.Null(inside.ErrorCode);
        Assert.Equal("acme", settings.GetValue("app.tenant"));

        settings.EndTransaction();
        Assert.Null(settings.GetValue("app.tenant"));
    }

    [Fact]
    public void SetLocalAppTenant_RestoresTheSessionValue()
    {
        var settings = new PgWireSessionSettings();
        Assert.True(settings.TryRun("SET app.tenant = 'acme'", false, false, out _));

        Assert.True(settings.TryRun("SET LOCAL app.tenant = 'globex'", inTransaction: true, inBlock: true, out _));
        Assert.Equal("globex", settings.GetValue("app.tenant"));

        settings.EndTransaction();
        Assert.Equal("acme", settings.GetValue("app.tenant"));
    }
}
