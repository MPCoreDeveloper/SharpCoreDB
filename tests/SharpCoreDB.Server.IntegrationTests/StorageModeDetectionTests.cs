// <copyright file="StorageModeDetectionTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Server.IntegrationTests;

using System.IO;
using SharpCoreDB.Server.Core.Tenancy;
using Xunit;

/// <summary>
/// Pins <see cref="TenantBackupRestoreService.IsSingleFile"/> (issue #612, slice 2): the single-file decision
/// must follow the *actual on-disk shape*, not the extension. An existing directory — even one named
/// <c>tenant.scdb</c>, which is exactly how the directory-only server engine materialises a database — is a
/// directory database, and must never be handed to the file copy/replace path.
/// </summary>
public sealed class StorageModeDetectionTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "scdb-storagemode-" + Guid.NewGuid().ToString("N"));

    public StorageModeDetectionTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void IsSingleFile_ExistingDirectoryNamedScdb_IsFalse()
    {
        var path = Path.Combine(_root, "tenant.scdb");
        Directory.CreateDirectory(path);

        Assert.False(TenantBackupRestoreService.IsSingleFile(path));
    }

    [Fact]
    public void IsSingleFile_ExistingRealFile_IsTrue()
    {
        var path = Path.Combine(_root, "tenant.scdb");
        File.WriteAllBytes(path, new byte[] { 1, 2, 3 });

        Assert.True(TenantBackupRestoreService.IsSingleFile(path));
    }

    [Fact]
    public void IsSingleFile_NonExistentScdbPath_IsTrue()
    {
        // A caller passing a not-yet-created `.scdb` still intends one file.
        Assert.True(TenantBackupRestoreService.IsSingleFile(Path.Combine(_root, "future.scdb")));
    }

    [Fact]
    public void IsSingleFile_NonExistentDirectoryPath_IsFalse()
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
