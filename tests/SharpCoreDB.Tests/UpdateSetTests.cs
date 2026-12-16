// <copyright file="UpdateSetTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using SharpCoreDB.DataStructures;
using Xunit;

/// <summary>
/// Unit tests for <see cref="UpdateSet"/> (U1, 2026-12-16): the single-assignment form the SQL batch
/// classifier now builds instead of a <c>Dictionary&lt;string, object&gt;</c> per canonical UPDATE statement.
/// The members must behave exactly like the one-entry dictionary they replace — same ordinal key lookup,
/// same enumeration shape, same indexer failure — while the dictionary-backed form keeps the caller's own
/// comparer and returns the caller's own map.
/// </summary>
public sealed class UpdateSetTests
{
    [Fact]
    public void SingleAssignment_BehavesLikeTheOneEntryDictionaryItReplaces()
    {
        var set = new UpdateSet("score", 42.5);

        Assert.True(set.IsSingle);
        Assert.Equal("score", set.SingleColumn);
        Assert.Equal(1, set.Count);
        Assert.True(set.ContainsKey("score"));
        Assert.False(set.ContainsKey("other"));
        Assert.True(set.TryGetValue("score", out var value));
        Assert.Equal(42.5, value);
        Assert.False(set.TryGetValue("other", out var missing));
        Assert.Null(missing);
        Assert.Equal(42.5, set["score"]);

        var entries = new List<KeyValuePair<string, object>>();
        foreach (var (column, assigned) in set)
        {
            entries.Add(new KeyValuePair<string, object>(column, assigned));
        }

        var entry = Assert.Single(entries);
        Assert.Equal("score", entry.Key);
        Assert.Equal(42.5, entry.Value);

        var materialized = set.ToDictionary();
        Assert.Single(materialized);
        Assert.Equal(42.5, materialized["score"]);
    }

    [Fact]
    public void SingleAssignment_KeyLookupIsOrdinalLikeTheClassifierDictionary()
    {
        // The classifier built `new Dictionary<string, object> { [setCol] = ... }`, whose default comparer is
        // ordinal: a case-different key was a miss there and must stay a miss here.
        var set = new UpdateSet("score", 1);

        Assert.False(set.ContainsKey("SCORE"));
        Assert.False(set.TryGetValue("SCORE", out _));
    }

    [Fact]
    public void SingleAssignment_IndexerThrowsForAMissingKey()
    {
        var set = new UpdateSet("score", 1);

        Assert.Throws<KeyNotFoundException>(() => _ = set["missing"]);
    }

    [Fact]
    public void DictionaryBacked_KeepsTheCallersComparerAndMap()
    {
        var map = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
        {
            ["score"] = 1,
            ["age"] = 2,
        };
        UpdateSet set = map;

        Assert.False(set.IsSingle);
        Assert.Null(set.SingleColumn);
        Assert.Equal(2, set.Count);
        Assert.True(set.ContainsKey("SCORE"));
        Assert.Same(map, set.ToDictionary());

        var entries = new List<string>();
        foreach (var (column, _) in set)
        {
            entries.Add(column);
        }

        Assert.Equal(2, entries.Count);
        Assert.Contains("score", entries);
        Assert.Contains("age", entries);
    }

    [Fact]
    public void NullArguments_AreRejectedAtConstruction()
    {
        Assert.Throws<ArgumentNullException>(() => new UpdateSet((Dictionary<string, object>)null!));
        Assert.Throws<ArgumentNullException>(() => new UpdateSet((string)null!, 1));
    }
}
