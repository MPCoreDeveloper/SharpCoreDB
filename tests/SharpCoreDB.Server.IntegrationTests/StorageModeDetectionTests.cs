// <copyright file="StorageModeDetectionTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Server.IntegrationTests;

using System.IO;
using SharpCoreDB.Server.Core.Tenancy;
using Xunit;

/// <summary>
/// Pins <see cref="TenantBackupRestoreService.IsSingleFile"/> (issue #612, slice 2). Detection is currently
/// keyed on the <c>.scdb</c> extension; refining it to the actual on-disk shape is deferred because probing the
/// config-derived path trips the Sonar S6549 / CodeQL path rules — that refinement must move behind a validated,
/// rooted path at startup. These facts lock the present contract so the deferral is explicit and the behaviour is
/// not changed silently.
/// </summary>
public sealed class StorageModeDetectionTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "scdb-storagemode-" + Guid.NewGuid().ToString("N"));

    public StorageModeDetectionTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void IsSingleFile_ScdbExtension_IsTrue()
    {
        Assert.True(TenantBackupRestoreService.IsSingleFile(Path.Combine(_root, "future.scdb")));
    }

    [Fact]
    public void IsSingleFile_ExistingScdbFile_IsTrue()
    {
        var path = Path.Combine(_root, "tenant.scdb");
        File.WriteAllBytes(path, new byte[] { 1, 2, 3 });

        Assert.True(TenantBackupRestoreService.IsSingleFile(path));
    }

    [Fact]
    public void IsSingleFile_NonScdbPath_IsFalse()
    {
        Assert.False(TenantBackupRestoreService.IsSingleFile(Path.Combine(_root, "future-dir")));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
