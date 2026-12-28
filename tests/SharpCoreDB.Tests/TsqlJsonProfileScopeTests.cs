// <copyright file="TsqlJsonProfileScopeTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Xunit;

/// <summary>
/// Issue #1029, the two scopes of the T-SQL JSON surface that do not need the table-valued FROM machinery:
/// <c>FOR JSON PATH</c> / <c>FOR JSON AUTO</c> is refused <b>by name</b> under <c>SqlDialectKind.TSql</c> (naming the
/// clause and the profile, instead of the parse noise the clause used to produce), and the T-SQL JSON spellings
/// (<c>ISJSON</c>, <c>JSON_VALUE</c>, <c>JSON_QUERY</c>, <c>JSON_PATH_EXISTS</c>, <c>JSON_MODIFY</c>, <c>JSON_CONTAINS</c>,
/// <c>OPENJSON</c>, <c>FOR JSON</c>) stay invalid — an error, never a value — under <c>Native</c> and <c>Postgres</c>,
/// because only the T-SQL profile routes <c>TsqlSqlFunctions.IsTsqlFunction</c>.
/// <para>
/// Issue #958 gave <c>JSON_VALUE</c>, <c>JSON_QUERY</c> and <c>JSON_EXISTS</c> an ANSI SQL:2023 meaning in every
/// profile, so those three are no longer unknown spellings outside T-SQL: <c>SqlJsonAnsiTests</c> pins them, and the
/// T-SQL profile still answers its own lax two-argument <c>JSON_VALUE</c>/<c>JSON_QUERY</c>
/// (<see cref="TsqlJsonSpellings_UnderTsqlProfile_AnswerValues"/>).
/// </para>
/// </summary>
public sealed class TsqlJsonProfileScopeTests
{
    private const string TsqlProfile = "T-SQL profile";

    [Theory]
    [InlineData("SELECT [id] FROM [t] FOR JSON PATH", "FOR JSON PATH", false)]
    [InlineData("SELECT [id] FROM [t] FOR JSON PATH", "FOR JSON PATH", true)]
    [InlineData("SELECT [id] FROM [t] FOR JSON AUTO", "FOR JSON AUTO", false)]
    [InlineData("SELECT [id] FROM [t] FOR JSON AUTO", "FOR JSON AUTO", true)]
    [InlineData("SELECT [id] FROM [t] ORDER BY [id] FOR JSON PATH, ROOT('rows')", "FOR JSON PATH", false)]
    public void Select_ForJsonUnderTsqlProfile_IsRefusedByName(string sql, string clause, bool singleFile)
    {
        var ex = Assert.ThrowsAny<Exception>(() => RunQuery(SqlDialectKind.TSql, singleFile, sql));

        Assert.Contains(clause, ex.Message, StringComparison.Ordinal);
        Assert.Contains(TsqlProfile, ex.Message, StringComparison.Ordinal);
        Assert.Contains("not supported", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ForJson_QuotedPhraseAndJsonColumn_UnderTsqlProfile_AreDataNotTheClause(bool singleFile)
    {
        using var host = new DialectProfileTestHost("SCDB_TsqlForJsonData", "forjsondata");
        var db = host.Open(SqlDialectKind.TSql, singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE [t] ([id] INTEGER, [json] TEXT)");
            db.ExecuteSQL("INSERT INTO [t] ([id], [json]) VALUES (1, N'{\"a\":1}')");

            // The refusal reads the statement, not the data: a literal that spells the clause is a value, and a column
            // named [json] is a name.
            Assert.Equal(["FOR JSON PATH"], Text(db.ExecuteQuery("SELECT 'FOR JSON PATH' AS v"), "v"));
            Assert.Equal(["{\"a\":1}"], Text(db.ExecuteQuery("SELECT [json] FROM [t]"), "json"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void TsqlJsonSpellings_UnderTsqlProfile_AnswerValues()
    {
        using var host = new DialectProfileTestHost("SCDB_TsqlJsonRouted", "jsonrouted");
        var db = host.Open(SqlDialectKind.TSql, singleFile: false);
        try
        {
            Assert.Equal(["1"], Text(db.ExecuteQuery("SELECT ISJSON('{\"a\":1}') AS v"), "v"));
            Assert.Equal(["1"], Text(db.ExecuteQuery("SELECT JSON_VALUE('{\"a\":1}', '$.a') AS v"), "v"));
            Assert.Equal(["{\"a\":1}"], Text(db.ExecuteQuery("SELECT JSON_QUERY('{\"a\":1}', '$') AS v"), "v"));
            Assert.Equal(["1"], Text(db.ExecuteQuery("SELECT JSON_PATH_EXISTS('{\"a\":1}', '$.a') AS v"), "v"));
            Assert.Equal(["{\"a\":2}"], Text(db.ExecuteQuery("SELECT JSON_MODIFY('{\"a\":1}', '$.a', 2) AS v"), "v"));

            // Issue #1051: JSON_CONTAINS (SQL Server 2025) — the document as text and as CAST(… AS json), the
            // search value's SQL type deciding the match, and the LIKE mode.
            Assert.Equal(["1"], Text(db.ExecuteQuery("SELECT JSON_CONTAINS('{\"a\":1}', 1, '$.a') AS v"), "v"));
            Assert.Equal(["1"], Text(db.ExecuteQuery(
                "SELECT JSON_CONTAINS(CAST('{\"a\":1}' AS json), 1, '$.a') AS v"), "v"));
            Assert.Equal(["0"], Text(db.ExecuteQuery("SELECT JSON_CONTAINS('{\"a\":1}', '1', '$.a') AS v"), "v"));
            Assert.Equal(["1"], Text(db.ExecuteQuery(
                "SELECT JSON_CONTAINS('{\"s\":\"dd\"}', 'dd', '$.s', 0) AS v"), "v"));
            Assert.Equal(["0"], Text(db.ExecuteQuery(
                "SELECT JSON_CONTAINS('{\"s\":\"dd\"}', 'd%', '$.s', 0) AS v"), "v"));
            Assert.Equal(["1"], Text(db.ExecuteQuery(
                "SELECT JSON_CONTAINS('{\"s\":\"dd\"}', 'd%', '$.s', 1) AS v"), "v"));

            // A boolean search value is the engine's stand-in for SQL Server's bit: it matches JSON true/false and
            // never a number (SQL Server 2025 answers 0 for `1` against true and 1 for `CAST(1 AS BIT)` against true).
            Assert.Equal(["1"], Text(db.ExecuteQuery(
                "SELECT JSON_CONTAINS('{\"f\":true}', CAST(1 AS BOOLEAN), '$.f') AS v"), "v"));
            Assert.Equal(["0"], Text(db.ExecuteQuery(
                "SELECT JSON_CONTAINS('{\"f\":false}', CAST(1 AS BOOLEAN), '$.f') AS v"), "v"));
            Assert.Equal(["0"], Text(db.ExecuteQuery(
                "SELECT JSON_CONTAINS('{\"a\":1}', CAST(1 AS BOOLEAN), '$.a') AS v"), "v"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(SqlDialectKind.Native, "ISJSON", "SELECT ISJSON('{}') AS v")]
    [InlineData(SqlDialectKind.Native, "JSON_PATH_EXISTS", "SELECT JSON_PATH_EXISTS('{\"a\":1}', '$.a') AS v")]
    [InlineData(SqlDialectKind.Native, "JSON_MODIFY", "SELECT JSON_MODIFY('{\"a\":1}', '$.a', 2) AS v")]
    [InlineData(SqlDialectKind.Native, "JSON_CONTAINS", "SELECT JSON_CONTAINS('{\"a\":1}', 1, '$.a') AS v")]
    [InlineData(SqlDialectKind.Native, "OPENJSON", "SELECT OPENJSON('{\"a\":1}') AS v")]
    [InlineData(SqlDialectKind.Postgres, "ISJSON", "SELECT ISJSON('{}') AS v")]
    [InlineData(SqlDialectKind.Postgres, "JSON_PATH_EXISTS", "SELECT JSON_PATH_EXISTS('{\"a\":1}', '$.a') AS v")]
    [InlineData(SqlDialectKind.Postgres, "JSON_MODIFY", "SELECT JSON_MODIFY('{\"a\":1}', '$.a', 2) AS v")]
    [InlineData(SqlDialectKind.Postgres, "JSON_CONTAINS", "SELECT JSON_CONTAINS('{\"a\":1}', 1, '$.a') AS v")]
    [InlineData(SqlDialectKind.Postgres, "OPENJSON", "SELECT OPENJSON('{\"a\":1}') AS v")]
    public void TsqlJsonSpellings_OutsideTsqlProfile_AreUnknownFunctions(
        SqlDialectKind dialect, string function, string sql)
    {
        var ex = Assert.ThrowsAny<Exception>(() => RunQuery(dialect, singleFile: false, sql));

        // Not routed, so the spelling answers an error instead of a value — the engine's unknown-function wording,
        // naming the function SQL Server would have answered.
        Assert.Contains("no such function", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(function, ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(SqlDialectKind.Native, "SELECT * FROM OPENJSON('{\"a\":1}')")]
    [InlineData(SqlDialectKind.Native, "SELECT * FROM OPENJSON('{\"a\":1}', '$.a')")]
    [InlineData(SqlDialectKind.Native, "SELECT * FROM OPENJSON('{\"a\":1}') WITH (a int '$.a')")]
    [InlineData(SqlDialectKind.Postgres, "SELECT * FROM OPENJSON('{\"a\":1}')")]
    [InlineData(SqlDialectKind.Postgres, "SELECT * FROM OPENJSON('{\"a\":1}') WITH (a int '$.a')")]
    public void OpenJsonFromSource_OutsideTsqlProfile_IsUnknownFunction(SqlDialectKind dialect, string sql)
    {
        var ex = Assert.ThrowsAny<Exception>(() => RunQuery(dialect, singleFile: false, sql));

        // SQL Server's row source is not SQLite's json_each and not PostgreSQL's jsonb functions: outside the T-SQL
        // profile the spelling is an unknown function, never a row set (issue #1029).
        Assert.Contains("no such function", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("OPENJSON", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void OpenJsonFromSource_UnderTsqlProfile_AnswersRows()
    {
        using var host = new DialectProfileTestHost("SCDB_TsqlOpenJson", "openjson");
        var db = host.Open(SqlDialectKind.TSql, singleFile: false);
        try
        {
            Assert.Equal(["1"], Text(db.ExecuteQuery("SELECT value FROM OPENJSON('{\"a\":1}')"), "value"));
            Assert.Equal(
                ["7"],
                Text(db.ExecuteQuery("SELECT id FROM OPENJSON('{\"id\":7}') WITH (id int '$.id')"), "id"));
            Assert.Empty(db.ExecuteQuery("SELECT * FROM OPENJSON('{\"a\":1}', '$.b')"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(SqlDialectKind.Native, "SELECT [id] FROM [t] FOR JSON PATH", "FOR JSON PATH")]
    [InlineData(SqlDialectKind.Native, "SELECT [id] FROM [t] FOR JSON AUTO", "FOR JSON AUTO")]
    [InlineData(SqlDialectKind.Postgres, "SELECT [id] FROM [t] FOR JSON PATH", "FOR JSON PATH")]
    [InlineData(SqlDialectKind.Postgres, "SELECT [id] FROM [t] FOR JSON AUTO", "FOR JSON AUTO")]
    public void ForJson_OutsideTsqlProfile_IsNotRouted(SqlDialectKind dialect, string sql, string clause)
    {
        var ex = Assert.ThrowsAny<Exception>(() => RunQuery(dialect, singleFile: false, sql));

        // Not the T-SQL profile's "not supported yet" answer: outside T-SQL the clause is a foreign spelling and the
        // statement answers an error instead of the plain rows the SELECT path used to return.
        Assert.Contains(clause, ex.Message, StringComparison.Ordinal);
        Assert.Contains("T-SQL spelling", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(TsqlProfile, ex.Message, StringComparison.Ordinal);
    }

    private static string[] Text(IEnumerable<Dictionary<string, object>> rows, string column) =>
        [.. rows.Select(row => Convert.ToString(row[column], CultureInfo.InvariantCulture) ?? "NULL")];

    private static void RunQuery(SqlDialectKind dialect, bool singleFile, string sql)
    {
        using var host = new DialectProfileTestHost("SCDB_TsqlJsonScope", "jsonscope");
        var db = host.Open(dialect, singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE [t] ([id] INTEGER, [name] TEXT)");
            db.ExecuteSQL("INSERT INTO [t] ([id], [name]) VALUES (1, 'a')");
            db.ExecuteQuery(sql);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }
}
