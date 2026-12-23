// <copyright file="PgWireCastsTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using SharpCoreDB.Server.Core;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// PostgreSQL's <c>value::type</c> casts, as client tools write them in their catalog queries, rewritten as the
/// <c>CAST(value AS type)</c> the engine reads.
/// </summary>
public sealed class PgWireCastsTests
{
    [Theory]
    [InlineData("SELECT c.relkind::text FROM pg_class c", "SELECT CAST(c.relkind AS text) FROM pg_class c")]
    [InlineData("SELECT a.attidentity::text, a.attgenerated::text FROM t", "SELECT CAST(a.attidentity AS text), CAST(a.attgenerated AS text) FROM t")]
    [InlineData("WHERE k.contype::text<>'n' ORDER BY k.contype::text<>'p'", "WHERE CAST(k.contype AS text)<>'n' ORDER BY CAST(k.contype AS text)<>'p'")]
    [InlineData("SELECT 'orders'::regclass", "SELECT CAST('orders' AS text)")]
    [InlineData("SELECT $1::int4", "SELECT CAST($1 AS int4)")]
    [InlineData("SELECT 1::bigint + 2", "SELECT CAST(1 AS bigint) + 2")]
    [InlineData("SELECT x::varchar(20)", "SELECT CAST(x AS varchar(20))")]
    [InlineData("SELECT x::numeric(10, 2)", "SELECT CAST(x AS numeric(10, 2))")]
    [InlineData("SELECT x::double precision FROM t", "SELECT CAST(x AS double precision) FROM t")]
    [InlineData("SELECT x::character varying FROM t", "SELECT CAST(x AS character varying) FROM t")]
    [InlineData("SELECT x::timestamp with time zone", "SELECT CAST(x AS timestamp with time zone)")]
    [InlineData("SELECT '{a,b}'::text[]", "SELECT CAST('{a,b}' AS text)")]
    [InlineData("SELECT x::pg_catalog.int4", "SELECT CAST(x AS int4)")]
    [InlineData("SELECT x::\"char\"", "SELECT CAST(x AS text)")]
    [InlineData("SELECT c.oid::oid", "SELECT CAST(c.oid AS bigint)")]
    [InlineData("SELECT lower(name)::text", "SELECT CAST(lower(name) AS text)")]
    [InlineData("SELECT (a + b)::text", "SELECT CAST((a + b) AS text)")]
    [InlineData("SELECT \"public\".\"t\".\"c\"::text", "SELECT CAST(\"public\".\"t\".\"c\" AS text)")]
    [InlineData("SELECT x::text::int", "SELECT CAST(CAST(x AS text) AS int)")]
    public void Rewrite_WritesTheCastTheEngineReads(string sql, string expected)
    {
        Assert.Equal(expected, PgWireCasts.Rewrite(sql));
    }

    [Theory]
    [InlineData("SELECT 'a::b' FROM t")]
    [InlineData("SELECT \"x::y\" FROM t")]
    [InlineData("SELECT 1 -- x::text")]
    [InlineData("SELECT $$a::b$$")]
    [InlineData("SELECT a FROM t")]
    public void Rewrite_LeavesTextNamesAndCommentsAlone(string sql)
    {
        Assert.Same(sql, PgWireCasts.Rewrite(sql));
    }
}
