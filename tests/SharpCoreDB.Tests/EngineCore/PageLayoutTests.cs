// <copyright file="PageLayoutTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.EngineCore;

using System;
using SharpCoreDB.Core.File;
using Xunit;

/// <summary>
/// Pins the page layout the storage engine writes (issue #630, the <c>Core/File/**</c> part of the <c>engine-core</c>
/// mutation slice): <see cref="PageHeader"/> and <see cref="PageSerializer"/>. These bytes are the on-disk contract, so a
/// mutant that flips an offset or a constant has to fail here before it can corrupt a file.
/// </summary>
public sealed class PageLayoutTests
{
    private const int PageSize = 4096;

    [Fact]
    public void PageHeader_Create_StampsTheMagicTheVersionAndTheFreeSpaceOffset()
    {
        var header = PageHeader.Create(pageType: 1, transactionId: 42);

        Assert.Equal(PageHeader.MagicConst, header.MagicNumber);
        Assert.Equal(PageHeader.CurrentVersion, header.Version);
        Assert.Equal(1, header.PageType);
        Assert.Equal(PageHeader.Size, header.FreeSpaceOffset);
        Assert.Equal(42UL, header.TransactionId);
        Assert.True(header.IsValid());
    }

    [Fact]
    public void PageHeader_IsValid_RejectsAWrongMagicOrVersion()
    {
        var header = PageHeader.Create(pageType: 1, transactionId: 0);
        header.MagicNumber = 0xDEAD_BEEF;
        Assert.False(header.IsValid());

        var wrongVersion = PageHeader.Create(pageType: 1, transactionId: 0);
        wrongVersion.Version = 99;
        Assert.False(wrongVersion.IsValid());
    }

    [Fact]
    public void PageSerializer_HeaderRoundTrips()
    {
        var header = PageHeader.Create(pageType: 2, transactionId: 7);
        header.EntryCount = 3;
        header.Checksum = 0x1234_5678;
        header.NextPageId = 9;

        Span<byte> buffer = stackalloc byte[PageHeader.Size];
        PageSerializer.WriteHeader(buffer, header);
        var read = PageSerializer.ReadHeader(buffer);

        Assert.Equal(header.MagicNumber, read.MagicNumber);
        Assert.Equal(header.Version, read.Version);
        Assert.Equal(header.PageType, read.PageType);
        Assert.Equal(header.EntryCount, read.EntryCount);
        Assert.Equal(header.Checksum, read.Checksum);
        Assert.Equal(header.TransactionId, read.TransactionId);
        Assert.Equal(header.NextPageId, read.NextPageId);
    }

    [Fact]
    public void PageSerializer_IntegerHelpers_RoundTrip()
    {
        Span<byte> buffer = stackalloc byte[16];

        PageSerializer.WriteInt32(buffer, -123456);
        Assert.Equal(-123456, PageSerializer.ReadInt32(buffer));

        PageSerializer.WriteInt64(buffer, long.MinValue + 5);
        Assert.Equal(long.MinValue + 5, PageSerializer.ReadInt64(buffer));

        PageSerializer.WriteUInt16(buffer, ushort.MaxValue);
        Assert.Equal(ushort.MaxValue, PageSerializer.ReadUInt16(buffer));

        PageSerializer.WriteUInt32(buffer, uint.MaxValue);
        Assert.Equal(uint.MaxValue, PageSerializer.ReadUInt32(buffer));

        PageSerializer.WriteUInt64(buffer, ulong.MaxValue);
        Assert.Equal(ulong.MaxValue, PageSerializer.ReadUInt64(buffer));
    }

    [Fact]
    public void PageSerializer_ComputeChecksum_IsStableAndContentSensitive()
    {
        ReadOnlySpan<byte> first = [1, 2, 3, 4];
        ReadOnlySpan<byte> same = [1, 2, 3, 4];
        ReadOnlySpan<byte> different = [1, 2, 3, 5];

        Assert.Equal(PageSerializer.ComputeChecksum(first), PageSerializer.ComputeChecksum(same));
        Assert.NotEqual(PageSerializer.ComputeChecksum(first), PageSerializer.ComputeChecksum(different));
    }

    [Fact]
    public void PageSerializer_CreatePage_ProducesAPageTheValidatorAccepts()
    {
        var header = PageHeader.Create(pageType: 3, transactionId: 1);
        byte[] data = [10, 20, 30, 40];
        var page = new byte[PageSize];

        PageSerializer.CreatePage(ref header, data, page);

        Assert.True(PageSerializer.ValidatePage(page));
        Assert.Equal(data.Length, header.EntryCount);
        Assert.Equal(PageHeader.Size + data.Length, header.FreeSpaceOffset);
    }

    [Fact]
    public void PageSerializer_ValidatePage_RejectsAnEmptyBuffer()
    {
        Assert.False(PageSerializer.ValidatePage(ReadOnlySpan<byte>.Empty));
        Assert.False(PageSerializer.ValidatePage(new byte[PageSize])); // no header, so no magic
    }

    [Fact]
    public void PageSerializer_CreatePage_RejectsATooSmallDestination()
    {
        var header = PageHeader.Create(pageType: 1, transactionId: 0);

        Assert.Throws<ArgumentException>(() => PageSerializer.CreatePage(ref header, ReadOnlySpan<byte>.Empty, new byte[16]));
    }

    [Fact]
    public void PageSerializer_CreatePage_RejectsDataLargerThanThePage()
    {
        var header = PageHeader.Create(pageType: 1, transactionId: 0);
        var tooMuch = new byte[PageSize];

        Assert.Throws<ArgumentException>(() => PageSerializer.CreatePage(ref header, tooMuch, new byte[PageSize]));
    }
}
