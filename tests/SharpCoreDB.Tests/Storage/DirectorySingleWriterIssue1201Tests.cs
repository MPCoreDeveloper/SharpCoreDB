// <copyright file="DirectorySingleWriterIssue1201Tests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Tests.Storage;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Storage;
using Xunit;

/// <summary>
/// Regression tests for issue #1201: directory-mode single-writer databases reject a second read-write open in
/// the same process, and reopen cleanly after the first handle closes.
/// </summary>
public sealed class DirectorySingleWriterIssue1201Tests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"scdb-dir-singlewriter-{Guid.NewGuid():N}");

    [Fact]
    public async Task SecondReadWriteOpen_ThrowsDatabaseInUse_AndReopenSeesRows()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<DatabaseFactory>();
        var options = new DatabaseOptions
        {
            StorageMode = StorageMode.Directory,
            CreateImmediately = true,
            DatabaseConfig = new DatabaseConfig { NoEncryptMode = true },
        };

        await using (var first = factory.CreateWithOptions(_directory, "pw", options))
        {
            first.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
            first.ExecuteSQL("INSERT INTO t (id, v) VALUES (1, 'one')");
            first.Flush();

            Assert.Throws<DatabaseInUseException>(() => factory.CreateWithOptions(_directory, "pw", options));
        }

        await using var reopened = factory.CreateWithOptions(_directory, "pw", options);
        var rows = reopened.ExecuteQuery("SELECT v FROM t WHERE id = 1");
        Assert.Single(rows);
        Assert.Equal("one", rows[0]["v"]?.ToString());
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
