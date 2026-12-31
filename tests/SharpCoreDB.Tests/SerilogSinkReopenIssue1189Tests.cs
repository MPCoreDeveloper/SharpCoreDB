// <copyright file="SerilogSinkReopenIssue1189Tests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using global::Serilog;
using SharpCoreDB.Serilog.Sinks;
using Xunit;

/// <summary>
/// Regression tests for issue #1189: Log.CloseAndFlush must release the log database so it can be reopened.
/// </summary>
public sealed class SerilogSinkReopenIssue1189Tests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"scdb-serilog-{Guid.NewGuid():N}");

    [Fact]
    public async Task CloseAndFlush_ReleasesHandles_AndReopenedDatabaseContainsLogs()
    {
        Directory.CreateDirectory(_directory);
        var dbPath = Path.Combine(_directory, "logs.scdb");

        Log.Logger = new LoggerConfiguration()
            .WriteTo.SharpCoreDB(path: dbPath, password: "lpw")
            .CreateLogger();
        Log.Information("Hello {Name}", "World");
        Log.Warning("Warning message {Code}", 42);
        Log.CloseAndFlush();

        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<DatabaseFactory>();
        await using var database = factory.Create(dbPath, "lpw");
        var rows = database.ExecuteQuery("SELECT COUNT(*) FROM Logs");
        Assert.True(Convert.ToInt64(rows[0].Values.First()) >= 2);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
        catch (IOException)
        {
            // best-effort cleanup
        }
    }
}
