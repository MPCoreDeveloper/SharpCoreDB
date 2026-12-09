// <copyright file="MemoryPoolTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.EngineCore;

using System;
using SharpCoreDB.Memory;
using Xunit;

/// <summary>
/// Pins the two allocation paths the engine relies on for hot loops (issue #630, the <c>Memory/**</c> part of the
/// <c>engine-core</c> mutation slice): <see cref="ObjectPool{T}"/> and <see cref="BufferPool"/>. The cases cover what a
/// mutant can silently change — reuse versus allocation, the reset hook, the size cap, the zeroing on return and the
/// statistics the profiler reads.
/// </summary>
public sealed class MemoryPoolTests
{
    internal sealed class PooledThing
    {
        public int Value { get; set; }

        public bool WasReset { get; set; }
    }

    [Fact]
    public void ObjectPool_RentOnAnEmptyPool_CreatesANewInstance()
    {
        var pool = new ObjectPool<PooledThing>();

        var rented = pool.Rent();

        Assert.NotNull(rented);
        Assert.Equal(0, pool.AvailableCount);
    }

    [Fact]
    public void ObjectPool_RentAfterReturn_ReusesTheSameInstance()
    {
        var pool = new ObjectPool<PooledThing>();
        var thing = pool.Rent();

        pool.Return(thing);
        var rentedAgain = pool.Rent();

        Assert.Same(thing, rentedAgain);
        Assert.Equal(0, pool.AvailableCount); // the pool is empty again after the rent
    }

    [Fact]
    public void ObjectPool_Rent_CountsReuseInTheStatistics()
    {
        var pool = new ObjectPool<PooledThing>();
        var thing = pool.Rent();
        pool.Return(thing);

        pool.Rent();

        var statistics = pool.GetStatistics();
        Assert.Equal(2, statistics.TotalRents);
        Assert.Equal(1, statistics.ReuseCount);
        Assert.Equal(0.5, statistics.ReusageRate, 3);
    }

    [Fact]
    public void ObjectPool_Return_InvokesTheResetAction()
    {
        var pool = new ObjectPool<PooledThing>(resetAction: thing => thing.WasReset = true);
        var thing = pool.Rent();

        pool.Return(thing);

        Assert.True(thing.WasReset);
    }

    [Fact]
    public void ObjectPool_ReturnBeyondTheCap_DiscardsTheExcess()
    {
        var pool = new ObjectPool<PooledThing>(maxPoolSize: 1);

        pool.Return(new PooledThing());
        pool.Return(new PooledThing());

        Assert.Equal(1, pool.AvailableCount);
    }

    [Fact]
    public void ObjectPool_Clear_DiscardsEverythingPooled()
    {
        var pool = new ObjectPool<PooledThing>();
        pool.Return(pool.Rent());

        pool.Clear();

        Assert.Equal(0, pool.AvailableCount);
    }

    [Fact]
    public void ObjectPool_Constructor_WithANonPositiveSize_Throws()
    {
        Assert.Throws<ArgumentException>(() => new ObjectPool<PooledThing>(maxPoolSize: 0));
    }

    [Fact]
    public void ObjectPool_RentUsing_ReturnsTheObjectToThePoolOnDispose()
    {
        var pool = new ObjectPool<PooledThing>();

        using (var handle = pool.RentUsing(out var thing))
        {
            Assert.NotNull(thing);
            Assert.Equal(0, pool.AvailableCount);
        }

        Assert.Equal(1, pool.AvailableCount);
    }

    [Fact]
    public void BufferPool_Rent_ReturnsAtLeastTheRequestedLength()
    {
        var pool = new BufferPool();

        var buffer = pool.Rent(1000);

        Assert.True(buffer.Length >= 1000, $"expected at least 1000 bytes, got {buffer.Length}");
    }

    [Fact]
    public void BufferPool_RentZero_ReturnsAnEmptyArray()
    {
        var pool = new BufferPool();

        Assert.Empty(pool.Rent(0));
    }

    [Fact]
    public void BufferPool_RentNegative_Throws()
    {
        var pool = new BufferPool();

        Assert.Throws<ArgumentException>(() => pool.Rent(-1));
    }

    [Fact]
    public void BufferPool_ReturnThenRent_ReusesTheSameBuffer()
    {
        var pool = new BufferPool();
        var buffer = pool.Rent(1024);

        pool.Return(buffer);
        var rentedAgain = pool.Rent(1024);

        Assert.Same(buffer, rentedAgain);
    }

    [Fact]
    public void BufferPool_Return_ZeroesTheBufferBeforePoolingIt()
    {
        var pool = new BufferPool();
        var buffer = pool.Rent(256);
        buffer.AsSpan().Fill(0xAB);

        pool.Return(buffer);

        Assert.All(buffer, value => Assert.Equal(0, value));
    }

    [Fact]
    public void BufferPool_ReturnOfAnUnmanagedSize_IsIgnored()
    {
        var pool = new BufferPool();

        pool.Return(new byte[7]);

        Assert.Equal(0, pool.GetStatistics().TotalBuffersPooled);
    }

    [Fact]
    public void BufferPool_RentUsing_ReturnsTheBufferToThePoolOnDispose()
    {
        var pool = new BufferPool();

        using (var handle = pool.RentUsing(512, out var buffer))
        {
            Assert.True(buffer.Length >= 512);
            Assert.Equal(0, pool.GetStatistics().TotalBuffersPooled);
        }

        Assert.Equal(1, pool.GetStatistics().TotalBuffersPooled);
    }

    [Fact]
    public void BufferPool_Clear_DiscardsThePooledBuffers()
    {
        var pool = new BufferPool();
        pool.Return(pool.Rent(128));

        pool.Clear();

        Assert.Equal(0, pool.GetStatistics().TotalBuffersPooled);
    }

    [Fact]
    public void BufferPool_Shared_IsASingleton()
    {
        Assert.Same(BufferPool.Shared, BufferPool.Shared);
    }
}
