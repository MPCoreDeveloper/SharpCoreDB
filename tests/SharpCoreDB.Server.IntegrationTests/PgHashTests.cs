// <copyright file="PgHashTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using SharpCoreDB.Server.Core;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Issue #914 follow-up, the hashes the advisory-lock endpoint evaluates: <c>hashtext</c> and
/// <c>hashtextextended</c> are PostgreSQL's lookup3 (<c>hash_bytes</c> / <c>hash_bytes_extended</c>). Every vector
/// below was read from PostgreSQL 18.7 on 2026-12-25
/// (<c>SELECT hashtext('…'), hashtextextended('…', seed)</c>), so a client's
/// <c>pg_advisory_xact_lock(hashtext($1))</c> names the same key as on PostgreSQL.
/// </summary>
public sealed class PgHashTests
{
    [Theory]
    [InlineData("", -1477818771)]
    [InlineData("a", 1075015857)]
    [InlineData("ab", 1718550461)]
    [InlineData("abc", -785388649)]
    [InlineData("abcd", -393934804)]
    [InlineData("abcdefgh", -1960928205)]
    [InlineData("abcdefghijk", -1483803693)]
    [InlineData("abcdefghijkl", -1586087212)]
    [InlineData("abcdefghijklm", 405849808)]
    [InlineData("hello world", 1021725223)]
    [InlineData("job-42", -959650134)]
    [InlineData("één", -1071901824)]
    [InlineData("The quick brown fox jumps over the lazy dog", -827430201)]
    public void Hashtext_MatchesPostgreSQL(string text, int expected) => Assert.Equal(expected, PgHash.Text(text));

    [Theory]
    [InlineData("", 0L, -6939563903564495251L)]
    [InlineData("a", 0L, 3591986179850072241L)]
    [InlineData("abc", 0L, -6747756470228489321L)]
    [InlineData("job-42", 0L, 8579768768522938026L)]
    [InlineData("één", 0L, -5759978859326073984L)]
    [InlineData("abc", 42L, 4423357919252764502L)]
    [InlineData("abcdefghijk", 0L, 3112909444737856467L)]
    [InlineData("abcdefghijkl", 0L, -7556637188122330412L)]
    [InlineData("ab", 7L, -8956144013057076362L)]
    [InlineData("The quick brown fox jumps over the lazy dog", 0L, 2182139051089226439L)]
    public void Hashtextextended_MatchesPostgreSQL(string text, long seed, long expected) =>
        Assert.Equal(expected, PgHash.TextExtended(text, seed));
}
