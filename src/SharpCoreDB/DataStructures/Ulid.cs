// <copyright file="Ulid.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

// ✅ RELOCATED: Moved from root to DataStructures/
// Original: SharpCoreDB/Ulid.cs
// New: SharpCoreDB/DataStructures/Ulid.cs
// Date: December 2025
// Reason: Data structure belongs with other data structures (TableInfo, ColumnInfo, etc.)

namespace SharpCoreDB;

using SharpCoreDB.Base32Encoding;
using System.Security.Cryptography;

/// <summary>
/// Represents a Universally Unique Lexicographically Sortable Identifier (ULID).
/// Modern C# 15 record type with Span-based operations.
/// 
/// Location: DataStructures/Ulid.cs
/// Purpose: Time-sortable unique identifier generation and parsing
/// Features: Record type, Span&lt;T&gt; for zero-allocation, cryptographic randomness
/// </summary>
/// <param name="Value">The string value of the ULID.</param>
public record Ulid(string Value)
{
    /// <summary>
    /// Initializes a new instance of the <see cref="Ulid"/> class with an empty value.
    /// </summary>
    public Ulid()
        : this(string.Empty)
    {
    }

    /// <summary>
    /// Creates a new ULID with the current timestamp.
    /// </summary>
    /// <returns>A new Ulid instance.</returns>
    public static Ulid NewUlid()
    {
        return NewUlid(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    /// <summary>
    /// Creates a new ULID with the specified timestamp.
    /// </summary>
    /// <param name="timestamp">The timestamp to use.</param>
    /// <returns>A new Ulid instance.</returns>
    public static Ulid NewUlid(DateTimeOffset timestamp)
    {
        return NewUlid(timestamp.ToUnixTimeMilliseconds());
    }

    /// <summary>
    /// Creates a new ULID with the specified timestamp.
    /// </summary>
    /// <param name="timestamp">The timestamp to use.</param>
    /// <returns>A new Ulid instance.</returns>
    public static Ulid NewUlid(DateTime timestamp)
    {
        return NewUlid(new DateTimeOffset(timestamp).ToUnixTimeMilliseconds());
    }

    /// <summary>
    /// Creates a new ULID with the specified timestamp in milliseconds since Unix epoch.
    /// Uses Span&lt;T&gt; for zero-allocation generation.
    /// </summary>
    /// <param name="timestamp">The timestamp in milliseconds.</param>
    /// <returns>A new Ulid instance.</returns>
    public static Ulid NewUlid(long timestamp)
    {
        if (timestamp < 0)
        {
            throw new ArgumentException("Timestamp must be a positive number.");
        }

        // The ULID standard limits the timestamp to 48 bits (max 2^48 - 1 milliseconds,
        // i.e. ~year 10889 AD). Reject larger values to stay within the 128-bit ULID range.
        if (timestamp > 0xFF_FF_FF_FF_FF_FF)
        {
            throw new ArgumentOutOfRangeException(nameof(timestamp), "Timestamp exceeds the ULID 48-bit limit.");
        }

        Span<byte> ulidBytes = stackalloc byte[16];

        for (int i = 5; i >= 0; i--)
        {
            ulidBytes[i] = (byte)(timestamp & 0xFF);
            timestamp >>= 8;
        }

        // Static Fill uses the shared thread-safe generator instead of allocating a fresh
        // RandomNumberGenerator per ULID; with a hidden _rowid on every keyless table this runs once
        // per inserted row (session 110: the INSERT stage profile attributed 259 B/row to validate-only,
        // almost all of it the per-row RNG + Base32 StringBuilder + ToArray round trip).
        RandomNumberGenerator.Fill(ulidBytes[6..]);

        string ulid = Base32.Encode(ulidBytes);
        return new Ulid(ulid);
    }

    /// <summary>
    /// Extracts the timestamp from a ULID.
    /// </summary>
    /// <param name="ulid">The ULID to extract from.</param>
    /// <returns>The timestamp as a DateTime.</returns>
    public static DateTime GetTimestampFromUlid(Ulid ulid)
    {
        if (ulid.Value.Length != 26)
        {
            throw new ArgumentException("Invalid ULID length. ULID should be 26 characters long.");
        }

        ReadOnlySpan<byte> bytes = Base32.Decode(ulid.Value[..10]);
        long timestamp = ExtractTimestamp(bytes);

        return DateTime.UnixEpoch.AddMilliseconds(timestamp);
    }

    /// <summary>
    /// Converts the ULID to a DateTime.
    /// </summary>
    /// <returns>The timestamp as a DateTime.</returns>
    public DateTime ToDateTime()
    {
        return GetTimestampFromUlid(this);
    }

    /// <summary>
    /// Converts the ULID to epoch milliseconds.
    /// </summary>
    /// <returns>The timestamp in milliseconds since Unix epoch.</returns>
    public long ToEpoch()
    {
        if (string.IsNullOrEmpty(this.Value) || this.Value.Length != 26)
        {
            return 0;
        }

        ReadOnlySpan<byte> bytes = Base32.Decode(this.Value[..10]);
        return ExtractTimestamp(bytes);
    }

    /// <summary>
    /// Converts the ULID to Unix time in milliseconds.
    /// </summary>
    /// <returns>The timestamp in milliseconds since Unix epoch.</returns>
    public long ToUnixTime()
    {
        return this.ToEpoch();
    }

    /// <summary>
    /// Extracts timestamp from byte span.
    /// </summary>
    private static long ExtractTimestamp(ReadOnlySpan<byte> bytes)
    {
        long timestamp = 0;
        for (int i = 0; i < 6; i++)
        {
            timestamp = timestamp << 8 | bytes[i];
        }

        return timestamp;
    }

    /// <summary>
    /// Returns the string representation of the ULID.
    /// </summary>
    /// <returns>The ULID value.</returns>
    public override string ToString()
    {
        return this.Value;
    }

    /// <summary>
    /// Checks if the ULID has a value.
    /// </summary>
    /// <returns>True if the ULID has a value, otherwise false.</returns>
    public bool HasValue()
    {
        return !string.IsNullOrEmpty(this.Value);
    }

    /// <summary>
    /// Tries to parse a string into a ULID.
    /// </summary>
    /// <param name="ulidString">The string to parse.</param>
    /// <param name="ulid">The parsed ULID if successful.</param>
    /// <returns>True if parsing was successful, otherwise false.</returns>
    public static bool TryParse(string ulidString, out Ulid? ulid)
    {
        ulid = null;

        if (string.IsNullOrEmpty(ulidString) || ulidString.Length != 26)
        {
            return false;
        }

        try
        {
            ReadOnlySpan<byte> bytes = Base32.Decode(ulidString);
            long timestamp = ExtractTimestamp(bytes);
            if (timestamp < 0)
            {
                return false;
            }

            ulid = new Ulid(ulidString);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Parses a string into a ULID.
    /// </summary>
    /// <param name="ulidString">The string to parse.</param>
    /// <returns>The parsed ULID.</returns>
    /// <exception cref="ArgumentException">Thrown when the ULID string is not valid.</exception>
    public static Ulid Parse(string ulidString)
    {
        if (string.IsNullOrEmpty(ulidString) || ulidString.Length != 26)
        {
            throw new ArgumentException("Invalid ULID string. ULID should be 26 characters long.");
        }

        try
        {
            ReadOnlySpan<byte> bytes = Base32.Decode(ulidString);
            long timestamp = ExtractTimestamp(bytes);
            if (timestamp < 0)
            {
                throw new ArgumentException("Invalid ULID string.");
            }

            return new Ulid(ulidString);
        }
        catch (FormatException)
        {
            throw new ArgumentException("Invalid ULID string format.");
        }
        catch (ArgumentException)
        {
            throw new ArgumentException("Invalid ULID string.");
        }
    }

    /// <summary>
    /// Converts a legacy ULID (generated before 1.9.5 with the non-spec-compliant Base32 encoding)
    /// into the equivalent ULID in the current ULID-spec-compliant encoding.
    /// The 128-bit value — timestamp and randomness — is preserved exactly; only the Base32 text
    /// encoding changes, so the converted ULID is interchangeable with other implementations.
    /// </summary>
    /// <param name="legacyUlid">The 26-character legacy ULID string.</param>
    /// <returns>A new <see cref="Ulid"/> with the same 128-bit value, encoded per the ULID spec.</returns>
    /// <exception cref="ArgumentException">Thrown when the string is not a valid legacy ULID.</exception>
    public static Ulid FromLegacy(string legacyUlid)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(legacyUlid);

        if (legacyUlid.Length != 26)
        {
            throw new ArgumentException("Invalid legacy ULID string. ULID should be 26 characters long.");
        }

        try
        {
            byte[] bytes = Base32.LegacyDecode(legacyUlid);
            if (bytes.Length != 16)
            {
                throw new ArgumentException("Invalid legacy ULID string length.");
            }

            return new Ulid(Base32.Encode(bytes));
        }
        catch (ArgumentException)
        {
            throw new ArgumentException("Invalid legacy ULID string.");
        }
    }

    /// <summary>
    /// Attempts to convert a legacy ULID (generated before 1.9.5) into the equivalent ULID in the
    /// current ULID-spec-compliant encoding. Returns false when the string is not a valid legacy ULID.
    /// </summary>
    /// <param name="legacyUlid">The 26-character legacy ULID string.</param>
    /// <param name="ulid">The converted ULID when successful; otherwise null.</param>
    /// <returns>True when the conversion succeeded.</returns>
    public static bool TryFromLegacy(string legacyUlid, out Ulid? ulid)
    {
        ulid = null;

        if (string.IsNullOrEmpty(legacyUlid) || legacyUlid.Length != 26)
        {
            return false;
        }

        try
        {
            ulid = FromLegacy(legacyUlid);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
