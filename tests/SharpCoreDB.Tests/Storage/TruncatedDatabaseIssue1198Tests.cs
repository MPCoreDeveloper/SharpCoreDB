// <copyright file="TruncatedDatabaseIssue1198Tests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Tests.Storage;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Storage.Scdb;
using Xunit;

/// <summary>
/// Regression tests for issue #1198: a half-truncated single-file database must fail on open with a corruption
/// error instead of reopening as an empty schema.
/// </summary>
public sealed class TruncatedDatabaseIssue1198Tests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpeningHalfTruncatedDatabase_ThrowsCorruptionError(bool noEncryptMode)
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<DatabaseFactory>();
        var path = Path.Combine(Path.GetTempPath(), $"truncated-{Guid.NewGuid():N}.scdb");
        try
        {
            var config = new DatabaseConfig { NoEncryptMode = noEncryptMode };
            await using (var db = factory.Create(path, "pw", config: config))
            {
                db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
                db.ExecuteSQL("INSERT INTO t (id, v) VALUES (1, 'hello')");
                db.Flush();
            }

            var bytes = File.ReadAllBytes(path);
            File.WriteAllBytes(path, bytes.AsSpan(0, bytes.Length / 2).ToArray());

            var exception = Record.Exception(() => factory.Create(path, "pw", config: config));

            Assert.NotNull(exception);
            Assert.True(
                exception is ScdbCorruptionException or InvalidDataException,
                $"Expected a truncation/corruption error, got {exception.GetType().Name}: {exception.Message}");
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }
}
