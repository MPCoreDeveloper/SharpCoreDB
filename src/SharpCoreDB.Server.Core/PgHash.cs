// <copyright file="PgHash.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Text;

namespace SharpCoreDB.Server.Core;

/// <summary>
/// PostgreSQL's <c>hashtext(text)</c> and <c>hashtextextended(text, bigint)</c> — the lookup3 hash of
/// <c>src/common/hashfn.c</c> (<c>hash_bytes</c> / <c>hash_bytes_extended</c>; issue #914 follow-up). The
/// advisory-lock endpoint evaluates these itself so <c>pg_advisory_xact_lock(hashtext($1))</c> names the same key
/// PostgreSQL names. The vectors pinned in <c>PgHashTests</c> were read from PostgreSQL 18.7.
/// </summary>
internal static class PgHash
{
    /// <summary>Computes <c>hashtext(text)</c>: the 32-bit hash as PostgreSQL returns it.</summary>
    /// <param name="text">The text to hash.</param>
    /// <returns>The hash, as a signed 32-bit value.</returns>
    public static int Text(string text) => unchecked((int)HashCore(Encoding.UTF8.GetBytes(text), 0).C);

    /// <summary>Computes <c>hashtextextended(text, seed)</c>: the 64-bit hash as PostgreSQL returns it.</summary>
    /// <param name="text">The text to hash.</param>
    /// <param name="seed">The seed; 0 is the common case and leaves the state unperturbed.</param>
    /// <returns>The hash, as a signed 64-bit value.</returns>
    public static long TextExtended(string text, long seed)
    {
        var (b, c) = HashCore(Encoding.UTF8.GetBytes(text), seed);
        return unchecked((long)(((ulong)b << 32) | c));
    }

    private static (uint B, uint C) HashCore(ReadOnlySpan<byte> key, long seed)
    {
        var length = key.Length;
        var a = 0x9e3779b9u + (uint)length + 3923095u;
        var b = a;
        var c = a;

        // If the seed is non-zero, use it to perturb the internal state.
        if (seed != 0)
        {
            a += (uint)(seed >> 32);
            b += (uint)seed;
            Mix(ref a, ref b, ref c);
        }

        var offset = 0;
        var remaining = length;
        while (remaining >= 12)
        {
            a += (uint)(key[offset] | (key[offset + 1] << 8) | (key[offset + 2] << 16) | (key[offset + 3] << 24));
            b += (uint)(key[offset + 4] | (key[offset + 5] << 8) | (key[offset + 6] << 16) | (key[offset + 7] << 24));
            c += (uint)(key[offset + 8] | (key[offset + 9] << 8) | (key[offset + 10] << 16) | (key[offset + 11] << 24));
            Mix(ref a, ref b, ref c);
            offset += 12;
            remaining -= 12;
        }

        Tail(ref a, ref b, ref c, key, offset, remaining);
        Final(ref a, ref b, ref c);
        return (b, c);
    }

    /// <summary>Adds the last 1 to 11 bytes: the tail of lookup3, one conditional per byte from the top down.</summary>
    private static void Tail(ref uint a, ref uint b, ref uint c, ReadOnlySpan<byte> key, int offset, int remaining)
    {
        if (remaining >= 11)
        {
            c += (uint)key[offset + 10] << 24;
        }

        if (remaining >= 10)
        {
            c += (uint)key[offset + 9] << 16;
        }

        if (remaining >= 9)
        {
            c += (uint)key[offset + 8] << 8;
        }

        if (remaining >= 8)
        {
            b += (uint)key[offset + 7] << 24;
        }

        if (remaining >= 7)
        {
            b += (uint)key[offset + 6] << 16;
        }

        if (remaining >= 6)
        {
            b += (uint)key[offset + 5] << 8;
        }

        if (remaining >= 5)
        {
            b += key[offset + 4];
        }

        if (remaining >= 4)
        {
            a += (uint)key[offset + 3] << 24;
        }

        if (remaining >= 3)
        {
            a += (uint)key[offset + 2] << 16;
        }

        if (remaining >= 2)
        {
            a += (uint)key[offset + 1] << 8;
        }

        if (remaining >= 1)
        {
            a += key[offset];
        }
    }

    private static uint Rotate(uint value, int bits) => (value << bits) | (value >> (32 - bits));

    private static void Mix(ref uint a, ref uint b, ref uint c)
    {
        a -= c;
        a ^= Rotate(c, 4);
        c += b;
        b -= a;
        b ^= Rotate(a, 6);
        a += c;
        c -= b;
        c ^= Rotate(b, 8);
        b += a;
        a -= c;
        a ^= Rotate(c, 16);
        c += b;
        b -= a;
        b ^= Rotate(a, 19);
        a += c;
        c -= b;
        c ^= Rotate(b, 4);
        b += a;
    }

    private static void Final(ref uint a, ref uint b, ref uint c)
    {
        c ^= b;
        c -= Rotate(b, 14);
        a ^= c;
        a -= Rotate(c, 11);
        b ^= a;
        b -= Rotate(a, 25);
        c ^= b;
        c -= Rotate(b, 16);
        a ^= c;
        a -= Rotate(c, 4);
        b ^= a;
        b -= Rotate(a, 14);
        c ^= b;
        c -= Rotate(b, 24);
    }
}
