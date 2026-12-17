// <copyright file="UlidAllocationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

#if NET11_0_OR_GREATER
namespace SharpCoreDB.Tests.Net11;

using SharpCoreDB;
using Xunit;

/// <summary>
/// Allocation canary for <see cref="Ulid.NewUlid()"/>. Every keyless table injects a hidden Ulid <c>_rowid</c>
/// column, so the insert path calls this once per row: the INSERT stage profile (session 110) measured
/// <c>validate-only</c> at 259 B/row, almost all of it the old per-ULID <c>RandomNumberGenerator.Create()</c>,
/// <c>Span.ToArray()</c> and <c>Base32.Encode</c> StringBuilder. The span encoder plus the shared RNG now leave
/// only the 26-char string and the <see cref="Ulid"/> record itself (measured 104 B/call).
/// </summary>
public sealed class UlidAllocationTests
{
    private const int WarmOps = 100;
    private const int MeasuredOps = 1_000;
    /// <summary>Ceiling above the measured 104 B/call (string + record) and far below the pre-change ~230 B.</summary>
    private const int CeilingBytesPerCall = 112;

    [Fact]
    [Trait("Category", "Allocation")]
    public void NewUlid_AllocatesOnlyTheRecordAndItsString()
    {
        for (int i = 0; i < WarmOps; i++)
        {
            _ = Ulid.NewUlid();
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < MeasuredOps; i++)
        {
            _ = Ulid.NewUlid();
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        double perCall = allocated / (double)MeasuredOps;
        Assert.True(
            allocated <= MeasuredOps * (long)CeilingBytesPerCall,
            $"Ulid.NewUlid allocated {allocated:N0} bytes for {MeasuredOps:N0} calls ({perCall:F0} B/call); at most {CeilingBytesPerCall} B/call was expected.");
    }
}
#endif
