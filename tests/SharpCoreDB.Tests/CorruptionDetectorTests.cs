// <copyright file="CorruptionDetectorTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.IO;
using System.Threading.Tasks;
using SharpCoreDB.Storage;
using SharpCoreDB.Storage.Scdb;
using Xunit;

/// <summary>
/// Pins the <see cref="CorruptionDetector"/> contract on a healthy database: every validation mode runs its own
/// depth without reporting corruption, the report carries a summary and the scanned volume, and the detector
/// refuses use after disposal. Up to 2.1.4 the detector had no test at all (0% covered).
/// </summary>
public sealed class CorruptionDetectorTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"SCDB_Corruption_{Guid.NewGuid():N}.scdb");
    private static readonly DatabaseOptions Options = new() { StorageMode = StorageMode.SingleFile, PageSize = 4096 };

    public void Dispose()
    {
        try { if (File.Exists(_path)) File.Delete(_path); } catch { }
    }

    [Theory]
    [InlineData(ValidationMode.Quick)]
    [InlineData(ValidationMode.Standard)]
    [InlineData(ValidationMode.Deep)]
    [InlineData(ValidationMode.Paranoid)]
    public async Task Validate_HealthyDatabase_ReportsNoCorruption(ValidationMode mode)
    {
        using var provider = SingleFileStorageProvider.Open(_path, Options);
        await provider.WriteBlockAsync("alpha", new byte[1024]);
        await provider.WriteBlockAsync("beta", new byte[2048]);

        using var detector = new CorruptionDetector(provider, mode);
        CorruptionReport report = await detector.ValidateAsync();

        Assert.False(report.IsCorrupted);
        Assert.Equal(CorruptionSeverity.None, report.Severity);
        Assert.Empty(report.Issues);
        Assert.False(string.IsNullOrWhiteSpace(report.Summary));
        Assert.Same(report.Summary, report.ToString());
        Assert.True(report.BytesScanned > 0);
        if (mode != ValidationMode.Quick)
        {
            Assert.True(report.BlocksValidated > 0);
        }
    }

    [Fact]
    public async Task Validate_EmptyDatabase_ReportsNoCorruption()
    {
        using var provider = SingleFileStorageProvider.Open(_path, Options);
        using var detector = new CorruptionDetector(provider);

        CorruptionReport report = await detector.ValidateAsync();

        Assert.False(report.IsCorrupted);
        Assert.Empty(report.Issues);
    }

    [Fact]
    public async Task Validate_DisposedDetector_Throws()
    {
        using var provider = SingleFileStorageProvider.Open(_path, Options);
        var detector = new CorruptionDetector(provider);
        detector.Dispose();
        detector.Dispose(); // idempotent

        await Assert.ThrowsAsync<ObjectDisposedException>(() => detector.ValidateAsync());
    }

    [Fact]
    public void Constructor_NullProvider_Throws() =>
        Assert.Throws<ArgumentNullException>(() => new CorruptionDetector(null!));
}
