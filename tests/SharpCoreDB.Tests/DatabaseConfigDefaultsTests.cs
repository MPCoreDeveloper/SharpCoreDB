// <copyright file="DatabaseConfigDefaultsTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests;

using Xunit;

/// <summary>
/// Pins the security-posture defaults for issue #531. <c>EnableAtRestRecordEncryption</c> flipped
/// from <c>false</c> (2.0.0.x) to <c>true</c> (2.2.0), and the constitution (Principle I) requires
/// encryption at rest by default. This test makes an accidental flip back a failing build rather than
/// a silent regression of the posture; flipping it requires an explicit owner decision, not a code
/// edit. The ~40% point-read cost of the default is documented on the property and in the 2.2.0
/// changelog.
/// </summary>
public sealed class DatabaseConfigDefaultsTests
{
    /// <summary>
    /// A freshly constructed config MUST encrypt per-record data at rest and MUST NOT be in raw
    /// (NoEncryptMode) mode.
    /// </summary>
    [Fact]
    public void DatabaseConfig_Default_EncryptsPerRecordAtRest()
    {
        var config = new DatabaseConfig();

        Assert.True(config.EnableAtRestRecordEncryption);
        Assert.False(config.NoEncryptMode);
    }

    /// <summary>
    /// <see cref="DatabaseConfig.Default"/> is the documented product default; it must carry the same
    /// encrypted-at-rest posture.
    /// </summary>
    [Fact]
    public void DatabaseConfig_DefaultPreset_EncryptsPerRecordAtRest()
    {
        var config = DatabaseConfig.Default;

        Assert.True(config.EnableAtRestRecordEncryption);
        Assert.False(config.NoEncryptMode);
    }
}
