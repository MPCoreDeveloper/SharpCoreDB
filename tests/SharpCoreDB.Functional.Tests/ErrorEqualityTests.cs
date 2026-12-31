// <copyright file="ErrorEqualityTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Functional.Tests;

/// <summary>
/// Regression tests for issue #1196: Error equality operators must agree with value Equals.
/// </summary>
public sealed class ErrorEqualityTests
{
    [Fact]
    public void Error_EqualityOperators_MatchValueEquality()
    {
        var left = Error.New("a");
        var right = Error.New("a");
        var different = Error.New("b");

        Assert.True(left == right);
        Assert.False(left != right);
        Assert.False(left == different);
        Assert.True(left != different);
        Assert.True((Error?)null == (Error?)null);
        Assert.False(left == null);
    }

    [Fact]
    public void Fin_Failures_WithEqualErrors_AreEqual()
    {
        var left = Fin<int>.Fail(Error.New("same"));
        var right = Fin<int>.Fail(Error.New("same"));

        Assert.True(left == right);
        Assert.True(left.Equals(right));
    }
}
