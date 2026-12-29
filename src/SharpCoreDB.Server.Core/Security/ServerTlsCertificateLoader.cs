// <copyright file="ServerTlsCertificateLoader.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace SharpCoreDB.Server.Core.Security;

/// <summary>
/// TLS settings for the PostgreSQL-wire binary protocol listener.
/// </summary>
/// <param name="ServerCertificate">Server certificate presented during the TLS handshake.</param>
/// <param name="EnabledProtocols">TLS protocol versions accepted by the listener.</param>
public sealed record BinaryProtocolTlsOptions(
    X509Certificate2 ServerCertificate,
    SslProtocols EnabledProtocols);

/// <summary>
/// Loads the server certificate and TLS protocol policy shared by the secure endpoints.
/// </summary>
public static class ServerTlsCertificateLoader
{
    /// <summary>
    /// Loads the configured server certificate. PFX/P12 files use <see cref="SecurityConfiguration.TlsCertificatePassword"/>;
    /// PEM/CRT files use <see cref="SecurityConfiguration.TlsPrivateKeyPath"/>.
    /// </summary>
    /// <param name="security">Security configuration.</param>
    /// <returns>A certificate with a usable private key for server-side TLS.</returns>
    public static X509Certificate2 Load(SecurityConfiguration security)
    {
        ArgumentNullException.ThrowIfNull(security);

        if (!security.TlsEnabled)
        {
            throw new InvalidOperationException("TLS must be enabled. Plain endpoints are not allowed.");
        }

        if (string.IsNullOrWhiteSpace(security.TlsCertificatePath))
        {
            throw new InvalidOperationException("TLS certificate path is required when TLS is enabled.");
        }

        var path = security.TlsCertificatePath;
        var extension = Path.GetExtension(path);
        if (extension.Equals(".pfx", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".p12", StringComparison.OrdinalIgnoreCase))
        {
            return X509CertificateLoader.LoadPkcs12FromFile(path, security.TlsCertificatePassword);
        }

        if (string.IsNullOrWhiteSpace(security.TlsPrivateKeyPath))
        {
            throw new InvalidOperationException("TLS private key path is required when TLS certificate is not a PFX file.");
        }

        using var pemCertificate = X509Certificate2.CreateFromPemFile(path, security.TlsPrivateKeyPath);
        return X509CertificateLoader.LoadPkcs12(pemCertificate.Export(X509ContentType.Pkcs12), password: null);
    }

    /// <summary>
    /// Resolves the configured minimum TLS version to enabled protocol flags.
    /// </summary>
    /// <param name="minimumTlsVersion">Configured minimum version (<c>Tls12</c> or <c>Tls13</c>).</param>
    /// <returns>Enabled TLS protocols.</returns>
    public static SslProtocols ResolveEnabledProtocols(string minimumTlsVersion)
        => minimumTlsVersion switch
        {
            "Tls12" => SslProtocols.Tls12 | SslProtocols.Tls13,
            "Tls13" => SslProtocols.Tls13,
            _ => throw new InvalidOperationException($"Unsupported TLS version: {minimumTlsVersion}"),
        };
}
