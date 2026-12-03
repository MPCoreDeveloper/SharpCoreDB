// <copyright file="ExecuteSelectConsoleSilenceTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System.Globalization;
using Microsoft.Extensions.DependencyInjection;

/// <summary>
/// <c>ExecuteSQL("SELECT …")</c> must not write result rows to stdout. It did until 2026-12-03 — one
/// <c>Console.WriteLine</c> per row, skipped only when <c>CI</c>/<c>TF_BUILD</c>/<c>GITHUB_ACTIONS</c> was
/// set — so a caller that ran 100 000 selects from a library got 100 000 lines on its own stdout. Measured
/// on this box: <c>SharpCoreDB.Benchmarks</c> produced a <b>10 GB</b> file in one B1 insert phase and a
/// further 49 MB per minute in the read phase before it was stopped. <c>ExecuteQuery</c> is the API that
/// returns rows; a library that also prints them hands the caller no way to opt out but an environment
/// variable meant for build servers.
/// </summary>
[Collection("SerialConsoleTests")]
public sealed class ExecuteSelectConsoleSilenceTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _path;

    public ExecuteSelectConsoleSilenceTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _path = Path.Combine(Path.GetTempPath(), $"SCDB_ConsoleSilence_{Guid.NewGuid():N}");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_path))
            {
                Directory.Delete(_path, true);
            }
        }
        catch (IOException)
        {
            // Best effort: a locked temp file must not fail the suite.
        }
    }

    /// <summary>
    /// The reporter's case: insert rows, run <c>ExecuteSQL("SELECT …")</c>, and assert stdout stayed empty
    /// while the rows are still reachable through <c>ExecuteQuery</c>.
    /// </summary>
    [Fact]
    public void ExecuteSQL_Select_ReturnsRowsWithoutWritingToTheConsole()
    {
        using var db = OpenDatabase();
        db.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT)");
        db.ExecuteSQL("INSERT INTO t (id, name) VALUES (1, 'alpha')");
        db.ExecuteSQL("INSERT INTO t (id, name) VALUES (2, 'beta')");

        var captured = new StringWriter(CultureInfo.InvariantCulture);
        var original = Console.Out;
        Console.SetOut(captured);
        try
        {
            db.ExecuteSQL("SELECT id, name FROM t");
        }
        finally
        {
            Console.SetOut(original);
        }

        Assert.Equal(string.Empty, captured.ToString());

        // The rows are still the caller's to read, through the API that returns them.
        var rows = db.ExecuteQuery("SELECT id, name FROM t ORDER BY id");
        Assert.Equal(2, rows.Count);
        Assert.Equal("alpha", Convert.ToString(rows[0]["name"], CultureInfo.InvariantCulture));
    }

    private Database OpenDatabase() => (Database)_factory.Create(
        _path,
        "pw",
        isReadOnly: false,
        config: new DatabaseConfig { NoEncryptMode = true });
}
