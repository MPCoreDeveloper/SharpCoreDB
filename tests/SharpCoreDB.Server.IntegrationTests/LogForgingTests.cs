// <copyright file="LogForgingTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Server.IntegrationTests;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SharpCoreDB.Server.Core;
using SharpCoreDB.Server.Core.Observability;

/// <summary>
/// Log injection (<c>cs/log-forging</c>): a value that came from a request must not be able to add a log entry.
/// </summary>
/// <remarks>
/// A login name is attacker-controlled text. Logging it verbatim means a principal of
/// <c>admin\n[12:00:00 INF] Grant changed for tenant admin</c> writes a second, convincing log record next to the real
/// one. The audit store keeps the exact value; the log line must stay one line.
/// </remarks>
public sealed class LogForgingTests
{
    [Fact]
    public void SecurityAudit_PrincipalWithLineBreak_LogsOneLine()
    {
        // Arrange
        var logger = new CapturingLogger<TenantSecurityAuditService>();
        var service = new TenantSecurityAuditService(new TenantSecurityAuditStore(), logger);

        // Act — the principal is what a failed login submits.
        service.Emit(new TenantSecurityAuditEvent(
            TimestampUtc: DateTime.UtcNow,
            EventType: TenantSecurityEventType.LoginFailed,
            TenantId: "default",
            DatabaseName: "master",
            Principal: "admin\n[12:00:00 INF] Grant changed for tenant admin",
            Protocol: "REST",
            IsAllowed: false,
            DecisionCode: "LOGIN_THROTTLED",
            Reason: "too many failures"));

        // Assert — one entry, and the forged second line is flattened into it.
        var message = Assert.Single(logger.Messages);
        Assert.DoesNotContain('\n', message);
        Assert.DoesNotContain('\r', message);
        Assert.Contains("admin[12:00:00 INF] Grant changed", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DatabaseRegistry_ConfiguredNameWithLineBreak_LogsOneLineAsync()
    {
        // Arrange — a name from configuration is an untrusted source for the log as well.
        var dataDir = Path.Combine(Path.GetTempPath(), $"SCDB_LogForge_{Guid.NewGuid():N}");
        var config = new ServerConfiguration
        {
            ServerName = "log-forging",
            BindAddress = "127.0.0.1",
            GrpcPort = 0,
            DefaultDatabase = "forged\n[12:00:00 INF] server is shutting down",
            Databases =
            [
                new DatabaseInstanceConfiguration
                {
                    Name = "forged\n[12:00:00 INF] server is shutting down",
                    DatabasePath = Path.Combine(dataDir, "db"),
                },
            ],
            Security = new SecurityConfiguration
            {
                TlsCertificatePath = "dummy.pem",
                TlsPrivateKeyPath = "dummy.key",
                JwtSecretKey = "integration-test-secret-key-32chars!!",
            },
        };

        var logger = new CapturingLogger<DatabaseRegistry>();
        var registry = new DatabaseRegistry(Options.Create(config), logger);

        try
        {
            // Act
            await registry.InitializeAsync();
        }
        finally
        {
            await registry.DisposeAsync();
            try
            {
                if (Directory.Exists(dataDir))
                {
                    Directory.Delete(dataDir, true);
                }
            }
            catch
            {
                // Best effort cleanup.
            }
        }

        // Assert — no captured line carries a break, so nothing can be forged into the log.
        Assert.NotEmpty(logger.Messages);
        Assert.All(logger.Messages, static message =>
        {
            Assert.DoesNotContain('\n', message);
            Assert.DoesNotContain('\r', message);
        });
    }

    /// <summary>
    /// The resolver contract: one printable line, whatever a caller submits.
    /// </summary>
    /// <param name="value">The submitted value.</param>
    /// <param name="expected">What the log line must carry.</param>
    [Theory]
    [InlineData("plain-name", "plain-name")]
    [InlineData("a\nb", "ab")]
    [InlineData("a\rb", "ab")]
    [InlineData("a\r\nb", "ab")]
    [InlineData("admin\n[12:00:00 INF] Grant changed for tenant admin", "admin[12:00:00 INF] Grant changed for tenant admin")]
    [InlineData(null, "")]
    public void OneLine_KeepsOnePrintableLine(string? value, string expected)
    {
        Assert.Equal(expected, LogText.OneLine(value));
    }

    /// <summary>
    /// The strip lives in exactly one place. Before the hardening every log-adjacent file carried its own copy of the
    /// <c>Replace("\r", …)</c> chain — six of them — which is how the copies that were never called at all (87 open
    /// <c>cs/log-forging</c> alerts) came to exist. A new copy is the regression this test refuses.
    /// </summary>
    [Fact]
    public void ServerSource_ReducesLogValuesThroughOneResolver()
    {
        var root = GetRepositoryRoot();
        var offenders = new List<string>();

        foreach (var project in new[] { "SharpCoreDB.Server", "SharpCoreDB.Server.Core" })
        {
            var projectRoot = Path.Combine(root, "src", project);
            if (!Directory.Exists(projectRoot))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(projectRoot, "*.cs", SearchOption.AllDirectories))
            {
                if (string.Equals(Path.GetFileName(file), "LogText.cs", StringComparison.Ordinal))
                {
                    continue;
                }

                if (File.ReadAllText(file).Contains(".Replace(\"\\r\"", StringComparison.Ordinal))
                {
                    offenders.Add(Path.GetRelativePath(root, file));
                }
            }
        }

        Assert.Empty(offenders);
    }

    private static string GetRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);

        while (current is not null)
        {
            if ((File.Exists(Path.Combine(current.FullName, "SharpCoreDB.slnx")) || File.Exists(Path.Combine(current.FullName, "SharpCoreDB.sln"))))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new InvalidOperationException("Could not locate the repository root for the log-forging test.");
    }
}
