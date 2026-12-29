// <copyright file="BinaryProtocolReaderResilienceTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using SharpCoreDB.Server.Core;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Issue #701: a Windows <see cref="System.Net.Sockets.NetworkStream"/> whose socket is closed while a read is pending
/// reports a <see cref="NullReferenceException"/> instead of <see cref="ObjectDisposedException"/>. The reader used to
/// let that escape, so the handler logged "Binary protocol error … NullReferenceException" and counted a failed request
/// for an ordinary client that went away. The reader now maps it to the disconnect it is — and keeps the message
/// semantics (partial reads reassembled, a peer that closes mid-message is an <see cref="EndOfStreamException"/>) while
/// reading through that mapping.
/// </summary>
public sealed class BinaryProtocolReaderResilienceTests
{
    [Fact]
    public async Task ReadMessageAsync_WhenTheSocketIsTornDownBeforeTheTypeByte_ReportsObjectDisposedException()
    {
        using var reader = new BinaryProtocolReader(new ScriptedStream(TornDown()));

        var ex = await Assert.ThrowsAsync<ObjectDisposedException>(() => reader.ReadMessageAsync(TestContext.Current.CancellationToken));

        Assert.IsType<NullReferenceException>(ex.InnerException);
    }

    [Fact]
    public async Task ReadMessageAsync_WhenTheSocketIsTornDownMidMessage_ReportsObjectDisposedException()
    {
        // The type byte arrives; the socket is torn down while the length is being read.
        using var reader = new BinaryProtocolReader(new ScriptedStream(Bytes("Q"u8.ToArray()), TornDown()));

        var ex = await Assert.ThrowsAsync<ObjectDisposedException>(() => reader.ReadMessageAsync(TestContext.Current.CancellationToken));

        Assert.IsType<NullReferenceException>(ex.InnerException);
    }

    [Fact]
    public async Task ReadMessageAsync_WhenTheSocketIsTornDownDuringThePayload_ReportsObjectDisposedException()
    {
        // Type byte and length arrive; the socket is torn down while the payload is being read.
        using var reader = new BinaryProtocolReader(
            new ScriptedStream(Bytes("Q"u8.ToArray()), Bytes([0, 0, 0, 8]), TornDown()));

        var ex = await Assert.ThrowsAsync<ObjectDisposedException>(() => reader.ReadMessageAsync(TestContext.Current.CancellationToken));

        Assert.IsType<NullReferenceException>(ex.InnerException);
    }

    [Fact]
    public async Task ReadMessageAsync_WhenThePeerClosesMidMessage_ThrowsEndOfStreamException()
    {
        using var reader = new BinaryProtocolReader(new ScriptedStream(Bytes("Q"u8.ToArray()), Closed()));

        await Assert.ThrowsAsync<EndOfStreamException>(() => reader.ReadMessageAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReadMessageAsync_WithBoundedLimit_WhenLengthExceedsLimit_ThrowsBeforeReadingPayload()
    {
        // Type 'p' plus a length of 1029 (1025 payload bytes), above the 1024-byte authentication bound.
        // No payload bytes are scripted: the reader must reject the header before trying to allocate or read them.
        using var reader = new BinaryProtocolReader(
            new ScriptedStream(Bytes([(byte)'p']), Bytes([0, 0, 4, 5])));

        await Assert.ThrowsAsync<InvalidDataException>(
            () => reader.ReadMessageAsync(1024, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReadMessageAsync_WithBoundedLimit_WhenEncodedLengthIsBelowHeader_ThrowsInvalidDataException()
    {
        using var reader = new BinaryProtocolReader(
            new ScriptedStream(Bytes([(byte)'p']), Bytes([0, 0, 0, 3])));

        await Assert.ThrowsAsync<InvalidDataException>(
            () => reader.ReadMessageAsync(1024, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReadMessageAsync_WhenTheMessageArrivesInPieces_ReassemblesIt()
    {
        // Every byte in its own read: the frame is type 'Q', length 7 (itself + the 3 payload bytes), payload "SEL".
        byte[] frame = [(byte)'Q', 0, 0, 0, 7, (byte)'S', (byte)'E', (byte)'L'];
        var steps = frame.Select(static value => Bytes([value])).ToArray();
        using var reader = new BinaryProtocolReader(new ScriptedStream(steps));

        var message = await reader.ReadMessageAsync(TestContext.Current.CancellationToken);

        Assert.NotNull(message);
        Assert.Equal((byte)'Q', message!.Type);
        Assert.Equal(7, message.Length);
        Assert.Equal("SEL"u8.ToArray(), message.Payload);
    }

    private static Func<Memory<byte>, int> TornDown() => static _ => throw new NullReferenceException("the socket was torn down");

    private static Func<Memory<byte>, int> Closed() => static _ => 0;

    private static Func<Memory<byte>, int> Bytes(byte[] data) => buffer =>
    {
        var count = Math.Min(data.Length, buffer.Length);
        data.AsSpan(0, count).CopyTo(buffer.Span);
        return count;
    };

    /// <summary>A stream that replays scripted read outcomes: bytes, a zero-length read (the peer closed) or a throw.</summary>
    private sealed class ScriptedStream(params Func<Memory<byte>, int>[] steps) : Stream
    {
        private readonly Queue<Func<Memory<byte>, int>> _steps = new(steps);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_steps.Count == 0)
            {
                return ValueTask.FromResult(0);
            }

            var step = _steps.Dequeue();
            try
            {
                return ValueTask.FromResult(step(buffer));
            }
            catch (Exception ex)
            {
                return ValueTask.FromException<int>(ex);
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
            => throw new NotSupportedException("The protocol reader is asynchronous.");

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
