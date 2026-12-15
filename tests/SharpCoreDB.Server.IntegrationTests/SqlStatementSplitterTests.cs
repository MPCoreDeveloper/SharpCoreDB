// <copyright file="SqlStatementSplitterTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using SharpCoreDB.Server.Core;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// A simple query's text is split into its statements at the semicolons PostgreSQL would split at: none inside a
/// string, a quoted identifier, a dollar-quoted body or a comment.
/// </summary>
public sealed class SqlStatementSplitterTests
{
    [Theory]
    [InlineData("SELECT 1", new[] { "SELECT 1" })]
    [InlineData("SELECT 1; SELECT 2;", new[] { "SELECT 1", "SELECT 2" })]
    [InlineData("SELECT 'a;b'; SELECT 'it''s;'", new[] { "SELECT 'a;b'", "SELECT 'it''s;'" })]
    [InlineData("SELECT E'a\\';b'; SELECT 2", new[] { "SELECT E'a\\';b'", "SELECT 2" })]
    [InlineData("SELECT \"x;y\" FROM t; SELECT 2", new[] { "SELECT \"x;y\" FROM t", "SELECT 2" })]
    [InlineData("SELECT $$a;b$$; SELECT $tag$c;$$;d$tag$", new[] { "SELECT $$a;b$$", "SELECT $tag$c;$$;d$tag$" })]
    [InlineData("SELECT $1; SELECT 2", new[] { "SELECT $1", "SELECT 2" })]
    [InlineData("SELECT 1 -- x;y\n; SELECT 2", new[] { "SELECT 1 -- x;y", "SELECT 2" })]
    [InlineData("SELECT 1 /* a; /* b; */ c; */; SELECT 2", new[] { "SELECT 1 /* a; /* b; */ c; */", "SELECT 2" })]
    [InlineData(";;  SELECT 1;;", new[] { "SELECT 1" })]
    public void Split_Text_ShouldReturnItsStatements(string sql, string[] expected)
    {
        Assert.Equal(expected, SqlStatementSplitter.Split(sql));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(";")]
    [InlineData(" ; ; ")]
    [InlineData("-- only a comment")]
    [InlineData("/* only a comment */ ;")]
    public void Split_TextWithNoStatement_ShouldReturnNone(string sql)
    {
        Assert.Empty(SqlStatementSplitter.Split(sql));
    }

    [Theory]
    [InlineData("-- Load enum fields\nSELECT 1", "SELECT 1")]
    [InlineData("/* a */ /* b */\n  SELECT 1", "SELECT 1")]
    [InlineData("SELECT 1 -- trailing", "SELECT 1 -- trailing")]
    public void Split_StatementAfterComments_ShouldStartAtItsFirstWord(string sql, string expected)
    {
        Assert.Equal(expected, Assert.Single(SqlStatementSplitter.Split(sql)));
    }
}
