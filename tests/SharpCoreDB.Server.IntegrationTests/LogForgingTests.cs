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
    /// An <see cref="ILogger{T}"/> that keeps the formatted messages so a test can inspect what would be written.
    /// </summary>
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            Messages.Add(formatter(state, exception));
        }
    }
}
