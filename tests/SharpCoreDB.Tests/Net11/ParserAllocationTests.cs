// <copyright file="ParserAllocationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

#if NET11_0_OR_GREATER
namespace SharpCoreDB.Tests.Net11;

using SharpCoreDB.DataStructures;
using SharpCoreDB.Services;
using Xunit;

/// <summary>
/// Allocation canaries for audit #9 (2026-12-16), measured the way the other allocation tests in this folder are:
/// warm the call shape, then read <see cref="GC.GetAllocatedBytesForCurrentThread"/> around a loop.
/// <para>
/// Before the change: <c>SqlFunctionNames.IsKnown("abs")</c> allocated a <c>ToUpperInvariant</c> copy
/// (36 B/call), <c>SimpleSelectPlan.TryCreate</c> allocated a <c>char[3]</c> per token and per WHERE value
/// (1,600 B/call measured), and <c>SqlParser.UnquoteSimpleIdentifiers</c> allocated a <c>char[2]</c> for the
/// trigger scan on every statement (32 B/call even with nothing to unquote) plus a string per bracketed
/// identifier. After the change the quoted figures are 0 B/call, 144 B/call (only the plan objects) and
/// 0 B/call for a plain statement / 272 B/call for a bracketed one.
/// </para>
/// </summary>
public sealed class ParserAllocationTests
{
    [Fact]
    [Trait("Category", "Allocation")]
    public void SqlFunctionNames_IsKnown_AllocatesNoPerNameCopy()
    {
        const int ops = 20_000;
        const double ceilingBytesPerCall = 1;

        for (int i = 0; i < 1_000; i++)
        {
            _ = SqlFunctionNames.IsKnown("abs");
            _ = SqlFunctionNames.IsKnown("coalesce");
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long before = GC.GetAllocatedBytesForCurrentThread();
        bool hit = false;
        for (int i = 0; i < ops; i++)
        {
            hit |= SqlFunctionNames.IsKnown(i % 2 == 0 ? "abs" : "coalesce");
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(hit);
        Assert.True(
            allocated <= ops * ceilingBytesPerCall,
            $"IsKnown allocated {allocated:N0} bytes for {ops:N0} names ({allocated / (double)ops:F2} B/call); at most {ceilingBytesPerCall} B/call was expected (was 36 B/call).");
    }

    [Fact]
    [Trait("Category", "Allocation")]
    public void SimpleSelectPlan_TryCreate_AllocatesOnlyThePlanObjects()
    {
        const int ops = 5_000;
        const double ceilingBytesPerCall = 400;

        var parts = "SELECT * FROM docs WHERE name = @n ORDER BY age LIMIT 5".Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < 100; i++)
        {
            _ = SimpleSelectPlan.TryCreate(parts);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long before = GC.GetAllocatedBytesForCurrentThread();
        int plans = 0;
        for (int i = 0; i < ops; i++)
        {
            if (SimpleSelectPlan.TryCreate(parts) is not null)
            {
                plans++;
            }
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(ops, plans);
        Assert.True(
            allocated <= ops * ceilingBytesPerCall,
            $"SimpleSelectPlan.TryCreate allocated {allocated:N0} bytes for {ops:N0} plans ({allocated / (double)ops:F1} B/call); at most {ceilingBytesPerCall} B/call was expected (was 1,600 B/call).");
    }

    [Fact]
    [Trait("Category", "Allocation")]
    public void UnquoteSimpleIdentifiers_AllocatesNothingWhenNothingIsQuoted()
    {
        const int ops = 20_000;
        const double ceilingBytesPerCall = 1;
        const string plain = "SELECT * FROM t WHERE a = 1";

        for (int i = 0; i < 1_000; i++)
        {
            _ = SqlParser.UnquoteSimpleIdentifiers(plain);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < ops; i++)
        {
            _ = SqlParser.UnquoteSimpleIdentifiers(plain);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(
            allocated <= ops * ceilingBytesPerCall,
            $"UnquoteSimpleIdentifiers allocated {allocated:N0} bytes for {ops:N0} plain statements ({allocated / (double)ops:F2} B/call); at most {ceilingBytesPerCall} B/call was expected (was 32 B/call).");
    }

    [Fact]
    [Trait("Category", "Allocation")]
    public void UnquoteSimpleIdentifiers_BracketedIdentifiers_StayUnderTheOldNeedleCopyFloor()
    {
        const int ops = 5_000;
        const double ceilingBytesPerCall = 340;
        const string bracketed = "SELECT [col_id] FROM [tbl] WHERE [name] = 'x'";

        for (int i = 0; i < 100; i++)
        {
            _ = SqlParser.UnquoteSimpleIdentifiers(bracketed);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < ops; i++)
        {
            _ = SqlParser.UnquoteSimpleIdentifiers(bracketed);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(
            allocated <= ops * ceilingBytesPerCall,
            $"UnquoteSimpleIdentifiers allocated {allocated:N0} bytes for {ops:N0} bracketed statements ({allocated / (double)ops:F1} B/call); at most {ceilingBytesPerCall} B/call was expected (was 408 B/call).");
    }
}
#endif
