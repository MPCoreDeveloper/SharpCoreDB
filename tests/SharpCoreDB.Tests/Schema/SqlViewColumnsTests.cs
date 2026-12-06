// <copyright file="SqlViewColumnsTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Schema;

using System;
using System.Collections.Generic;
using System.Linq;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Services;
using Xunit;

/// <summary>
/// The projection reader behind issue #570 (<c>SqlViewColumns</c>) is pure decision logic: every branch decides a
/// column's name or type, and a green suite that only creates one view executes it without pinning it. The nightly
/// mutation slice <c>engine-metadata</c> measured 109 uncovered and 63 surviving mutants here, so these cases pin the
/// branches directly instead of through a database.
/// </summary>
public sealed class SqlViewColumnsTests
{
    [Fact]
    public void Describe_WithDistinct_IgnoresTheQuantifier()
        => Assert.Equal(["name"], Describe("SELECT DISTINCT name FROM employees").Select(column => column.Name));

    [Fact]
    public void Describe_WithAll_IgnoresTheQuantifier()
        => Assert.Equal(["name"], Describe("SELECT ALL name FROM employees").Select(column => column.Name));

    [Fact]
    public void Describe_WithAStar_ExpandsEveryBaseColumn()
    {
        var columns = Describe("SELECT * FROM employees");

        Assert.Equal(["id", "name", "salary"], columns.Select(column => column.Name));
        Assert.Equal(["Integer", "String", "Integer"], columns.Select(column => column.DataType));
    }

    [Fact]
    public void Describe_WithAQualifiedStar_ExpandsOnlyForTheSameSource()
    {
        Assert.Equal(["id", "name", "salary"], Describe("SELECT employees.* FROM employees").Select(column => column.Name));
        Assert.Empty(Describe("SELECT other.* FROM employees"));
    }

    [Fact]
    public void Describe_WithAnAliasedExpression_KeepsTheAliasAndReportsString()
    {
        var column = Assert.Single(Describe("SELECT salary * 2 AS doubled FROM employees"));

        Assert.Equal("doubled", column.Name);
        Assert.Equal("String", column.DataType);
    }

    [Fact]
    public void Describe_WithAnImplicitAlias_KeepsTheAlias()
        => Assert.Equal("who", Assert.Single(Describe("SELECT name who FROM employees")).Name);

    [Fact]
    public void Describe_WithAnUnaliasedExpression_KeepsItsText()
    {
        var column = Assert.Single(Describe("SELECT salary + 1 FROM employees"));

        Assert.Equal("salary + 1", column.Name);
        Assert.Equal("String", column.DataType);
    }

    [Fact]
    public void Describe_WithAQualifiedColumn_KeepsTheBaseType()
    {
        var column = Assert.Single(Describe("SELECT employees.salary FROM employees"));

        Assert.Equal("salary", column.Name);
        Assert.Equal("Integer", column.DataType);
    }

    [Fact]
    public void Describe_WithAQuotedColumn_UnquotesIt()
        => Assert.Equal("name", Assert.Single(Describe("SELECT \"name\" FROM employees")).Name);

    [Fact]
    public void Describe_WithACommaInsideAQuotedIdentifier_DoesNotSplit()
    {
        var columns = Describe("SELECT \"a,b\", salary FROM employees");

        Assert.Equal(["a,b", "salary"], columns.Select(column => column.Name));
    }

    [Fact]
    public void Describe_WithNestedParentheses_SplitsOnlyTopLevelCommas()
    {
        var columns = Describe("SELECT COALESCE(name, 'x') AS label, salary FROM employees");

        Assert.Equal(["label", "salary"], columns.Select(column => column.Name));
        Assert.Equal("Integer", columns[1].DataType);
    }

    [Fact]
    public void Describe_WithAFunctionCall_KeepsItsText()
        => Assert.Equal("MAX(salary)", Assert.Single(Describe("SELECT MAX(salary) FROM employees")).Name);

    [Fact]
    public void Describe_WithASubquerySource_KeepsTheNamesWithoutTypes()
    {
        var column = Assert.Single(Describe("SELECT alias FROM (SELECT id AS alias FROM employees) inner_query"));

        Assert.Equal("alias", column.Name);
        Assert.Equal("String", column.DataType);
    }

    [Fact]
    public void Describe_WithAnUnknownBaseTable_KeepsTheNamesAndReportsString()
    {
        var column = Assert.Single(Describe("SELECT whatever FROM somewhere_else"));

        Assert.Equal("whatever", column.Name);
        Assert.Equal("String", column.DataType);
    }

    [Fact]
    public void Describe_WithoutFrom_ReturnsTheProjection()
        => Assert.Equal("one", Assert.Single(Describe("SELECT 1 AS one")).Name);

    [Fact]
    public void Describe_WithLowercaseAndATrailingSemicolon_IsRead()
        => Assert.Equal(["name"], Describe("select name from employees;").Select(column => column.Name));

    [Fact]
    public void Describe_WithANonSelectDefinition_ReturnsEmpty()
    {
        Assert.Empty(Describe("DELETE FROM employees"));
        Assert.Empty(Describe(string.Empty));
    }

    [Fact]
    public void Describe_ReportsEachColumnsPosition()
    {
        var columns = Describe("SELECT id, name, salary FROM employees");

        Assert.Equal([0, 1, 2], columns.Select(column => column.Ordinal));
        Assert.All(columns, column => Assert.Equal("v", column.Table));
    }

    private static IReadOnlyList<ColumnInfo> Describe(string definition) =>
        SqlViewColumns.Describe("v", definition, ResolveTable);

    private static IReadOnlyList<ColumnInfo> ResolveTable(string tableName) =>
        tableName.Equals("employees", StringComparison.OrdinalIgnoreCase)
            ? [
                new ColumnInfo { Table = "employees", Name = "id", DataType = "Integer", Ordinal = 0 },
                new ColumnInfo { Table = "employees", Name = "name", DataType = "String", Ordinal = 1 },
                new ColumnInfo { Table = "employees", Name = "salary", DataType = "Integer", Ordinal = 2 },
            ]
            : [];
}
