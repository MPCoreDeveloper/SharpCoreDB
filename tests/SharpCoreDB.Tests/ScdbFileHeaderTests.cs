// <copyright file="ScdbFileHeaderTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Runtime.CompilerServices;
using SharpCoreDB.Storage.Scdb;
using Xunit;

namespace SharpCoreDB.Tests;

/// <summary>
/// The SCDB header block is 512 bytes on disk while the struct is smaller — the tail is padding.
/// </summary>
/// <remarks>
/// <c>ScdbFileHeader.WriteTo</c> copied <c>HEADER_SIZE</c> bytes out of the struct, so it read past the struct's
/// end: the padding took whatever was on the stack (nondeterministic file bytes, including adjacent stack memory),
/// and on a thread-pool continuation the overread could cross an unmapped page and abort the process with
/// <c>AccessViolationException</c> — which is how it was found (coverage job, 2026-12-09). These tests pin the
/// block size, the zeroed padding and the round-trip.
/// </remarks>
public sealed class ScdbFileHeaderTests
{
    [Fact]
    public void HeaderBlock_IsAtLeastTheStructSize()
    {
        Assert.True(
            ScdbFileHeader.SIZE_IN_BYTES <= ScdbFileHeader.HEADER_SIZE,
            $"the struct is {ScdbFileHeader.SIZE_IN_BYTES} bytes but the block is {ScdbFileHeader.HEADER_SIZE}");
    }

    [Fact]
    public void WriteTo_CopiesTheStructAndZeroesTheHeaderPadding()
    {
        var header = ScdbFileHeader.CreateDefault();
        var buffer = new byte[ScdbFileHeader.HEADER_SIZE];
        Array.Fill(buffer, (byte)0xFF);

        header.WriteTo(buffer);

        var padding = buffer.AsSpan(ScdbFileHeader.SIZE_IN_BYTES);
        Assert.NotEmpty(padding.ToArray());
        Assert.All(padding.ToArray(), static value => Assert.Equal(0, value));
    }

    [Fact]
    public void WriteTo_ThenParse_RoundTripsTheFields()
    {
        var header = ScdbFileHeader.CreateDefault(4096);
        header.LastTransactionId = 42;
        header.TotalRecords = 7;

        var buffer = new byte[ScdbFileHeader.HEADER_SIZE];
        header.WriteTo(buffer);

        var parsed = ScdbFileHeader.Parse(buffer);

        Assert.Equal(ScdbFileHeader.MAGIC, parsed.Magic);
        Assert.Equal(ScdbFileHeader.CURRENT_VERSION, parsed.FormatVersion);
        Assert.Equal(header.PageSize, parsed.PageSize);
        Assert.Equal(ScdbFileHeader.HEADER_SIZE, parsed.HeaderSize);
        Assert.Equal(42UL, parsed.LastTransactionId);
        Assert.Equal(7UL, parsed.TotalRecords);
        Assert.Equal(ScdbFileHeader.SIZE_IN_BYTES, Unsafe.SizeOf<ScdbFileHeader>());
    }

    [Fact]
    public void WriteTo_RejectsABufferSmallerThanTheBlock()
    {
        var header = ScdbFileHeader.CreateDefault();
        var tooSmall = new byte[ScdbFileHeader.HEADER_SIZE - 1];

        Assert.Throws<ArgumentException>(() => header.WriteTo(tooSmall));
    }
}
