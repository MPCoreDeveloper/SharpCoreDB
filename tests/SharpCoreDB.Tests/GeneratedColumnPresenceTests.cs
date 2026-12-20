// <copyright file="GeneratedColumnPresenceTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using SharpCoreDB.DataStructures;
using SharpCoreDB.Services;
using System.Collections.Generic;
using Xunit;

/// <summary>
/// A table's generated-column list carries one entry per column, null for a plain column, so its length does not say
/// whether the table has a computed column. Every table created through SQL, loaded from disk or built with
/// <c>AddColumn</c> has such a list, and the length test sent each of its UPDATEs through the per-row copy and evaluation
/// only computed columns need: the in-place UPDATE allocation canary rose from 1,472 to 2,560 bytes per update.
/// </summary>
public sealed class GeneratedColumnPresenceTests
{
    [Fact]
    public void AnyGenerated_OnlyPlainColumns_IsFalse()
    {
        Assert.False(GeneratedColumnEvaluator.AnyGenerated([null, null, null]));
        Assert.False(GeneratedColumnEvaluator.AnyGenerated([null, "", "  "]));
        Assert.False(GeneratedColumnEvaluator.AnyGenerated([]));
    }

    [Fact]
    public void AnyGenerated_OneComputedColumn_IsTrue()
    {
        Assert.True(GeneratedColumnEvaluator.AnyGenerated([null, "a * 2", null]));
    }

    [Fact]
    public void AnyGenerated_TableBuiltWithAddColumn_IsFalse()
    {
        // AddColumn appends one entry per column, so the list is never empty after it.
        var table = new Table();
        table.AddColumn(new ColumnDefinition { Name = "id", DataType = "INTEGER", IsPrimaryKey = true });
        table.AddColumn(new ColumnDefinition { Name = "age", DataType = "INTEGER" });

        Assert.Equal(2, table.GeneratedColumnExpressions.Count);
        Assert.False(GeneratedColumnEvaluator.AnyGenerated(table.GeneratedColumnExpressions));
    }

    [Fact]
    public void AnyGenerated_TableWithComputedColumn_IsTrue()
    {
        var table = new Table();
        table.AddColumn(new ColumnDefinition { Name = "a", DataType = "INTEGER" });
        table.AddColumn(new ColumnDefinition { Name = "d", DataType = "INTEGER", GeneratedExpression = "a * 2" });

        Assert.True(GeneratedColumnEvaluator.AnyGenerated(table.GeneratedColumnExpressions));
        Assert.Equal(new List<string?> { null, "a * 2" }, table.GeneratedColumnExpressions);
    }
}
