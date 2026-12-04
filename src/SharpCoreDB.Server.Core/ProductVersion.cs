// <copyright file="ProductVersion.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Server.Core;

/// <summary>
/// The one place the server answers "which version am I?".
/// <para>
/// Every user-visible product version is read from the assembly here instead of being spelled out per call
/// site. Three located literals had drifted at once — measured 2026-12-04 on a 2.3.1 build: the REST root
/// document (<c>/</c>) and the detailed health payload both said <c>1.7.0</c>, and the gRPC
/// <c>ConnectResponse.ServerVersion</c> said <c>1.5.0</c>, so a client (SCDMS reads the value the server
/// reports) was told the wrong release on every handshake. The PostgreSQL-wire <c>version()</c> string had
/// already been fixed the same way; it now shares this resolver rather than keeping a fourth copy.
/// </para>
/// </summary>
public static class ProductVersion
{
    /// <summary>
    /// Gets the product version advertised to clients, in three components (<c>2.3.1</c>): the assembly
    /// version of <c>SharpCoreDB.Server.Core</c>, which every server artifact is released with.
    /// </summary>
    public static string Current { get; } = Resolve();

    private static string Resolve()
    {
        var version = typeof(ProductVersion).Assembly.GetName().Version;
        return version is null ? "0.0.0" : version.ToString(3);
    }
}
