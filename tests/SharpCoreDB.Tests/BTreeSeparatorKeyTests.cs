// <copyright file="BTreeSeparatorKeyTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System.Globalization;
using System.Linq;
using SharpCoreDB.DataStructures;
using Xunit;

/// <summary>
/// Updating a key that is a B+ tree separator (session 131).
/// <para>
/// <see cref="BTree{TKey, TValue}"/> is a B+ tree: a separator is the smallest key of its right child
/// (<c>SplitChild</c> keeps the middle key in the right leaf and promotes a copy), and <c>Search</c> descends
/// right on equality. The insert descent used to move right only after a split and only for a strictly greater
/// key, so <c>Insert</c> of a key equal to a separator walked into the left leaf and added a second entry there
/// while <c>Search</c> kept answering with the old value. For the primary-key index that old value is the
/// tombstoned position of a deleted row, so the scan's current-version filter dropped the re-inserted row (see
/// <see cref="DeleteInsertSameKeyTests"/>).
/// </para>
/// </summary>
public sealed class BTreeSeparatorKeyTests
{
    /// <summary>
    /// The 128th insert splits the root leaf (degree 64: 127 keys per node → 63 left / 64 right, separator = the
    /// 64th key). Re-inserting that separator key must update the one entry <c>Search</c> finds.
    /// </summary>
    [Fact]
    public void Update_KeyEqualToTheFirstSeparator_SearchReturnsTheNewValue()
    {
        // Arrange — ids 1..130: the split happens on key 128, separator is key 64.
        var tree = new BTree<int, string>();
        for (var k = 1; k <= 130; k++)
        {
            tree.Insert(k, $"v{k}");
        }

        // Act
        tree.Insert(64, "updated");

        // Assert — Search answers the new value and the tree holds one entry per key.
        var (found, value) = tree.Search(64);
        Assert.True(found);
        Assert.Equal("updated", value);

        var pairs = tree.InOrderTraversal().ToList();
        Assert.Equal(130, pairs.Count);
        Assert.Equal(130, pairs.Select(p => p.Key).Distinct().Count());
        Assert.Equal("updated", pairs.Single(p => p.Key == 64).Item2);
    }

    /// <summary>
    /// A deeper tree: re-inserting every key of 600 (several separator levels) updates every entry, Search
    /// answers the new value for all of them and the traversal has no duplicate keys.
    /// </summary>
    [Fact]
    public void Update_EveryKeyOfALargerTree_SearchReturnsTheNewValueAndTheTraversalHasNoDuplicates()
    {
        // Arrange
        var tree = new BTree<int, string>();
        for (var k = 1; k <= 600; k++)
        {
            tree.Insert(k, $"v{k}");
        }

        // Act — every key with a new value, separator keys included.
        for (var k = 1; k <= 600; k++)
        {
            tree.Insert(k, $"u{k}");
        }

        // Assert
        for (var k = 1; k <= 600; k++)
        {
            var (found, value) = tree.Search(k);
            Assert.True(found, $"key {k} not found after the update");
            Assert.Equal($"u{k}", value);
        }

        var pairs = tree.InOrderTraversal().ToList();
        Assert.Equal(600, pairs.Count);
        Assert.Equal(600, pairs.Select(p => p.Key).Distinct().Count());
        Assert.Equal(1, pairs[0].Key);
        Assert.Equal(600, pairs[^1].Key);
        Assert.Equal(600, tree.RangeScan(1, 600).Count());
    }

    /// <summary>
    /// String keys shaped like the primary-key index (<c>BTree&lt;string, long&gt;</c> keyed by the PK's text):
    /// re-inserting every key — a DELETE + INSERT of the same primary key is this update shape — leaves every
    /// key searchable with its new position and the traversal one entry per key.
    /// </summary>
    [Fact]
    public void Update_StringKeysLikeThePrimaryKeyIndex_StaySearchableAndUnique()
    {
        // Arrange — the 300-row shape of the session-131 repro (ids 2000..2299, separators 2063 / 2126 / 2189).
        var tree = new BTree<string, long>();
        for (var k = 0; k < 300; k++)
        {
            tree.Insert((2000 + k).ToString(CultureInfo.InvariantCulture), k);
        }

        // Act
        for (var k = 0; k < 300; k++)
        {
            tree.Insert((2000 + k).ToString(CultureInfo.InvariantCulture), 10_000 + k);
        }

        // Assert
        for (var k = 0; k < 300; k++)
        {
            var (found, value) = tree.Search((2000 + k).ToString(CultureInfo.InvariantCulture));
            Assert.True(found, $"key {2000 + k} not found after the update");
            Assert.Equal(10_000 + k, value);
        }

        Assert.Equal(300, tree.InOrderTraversal().Count());
    }
}
