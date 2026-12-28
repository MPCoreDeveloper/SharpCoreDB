// <copyright file="SqlJsonAnsiTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Issue #958, the ANSI SQL:2023 SQL/JSON spellings of the default (<see cref="SqlDialectKind.Native"/>) surface, and
/// the pinning class <c>CONFORMANCE.md</c> names for the SQL/JSON row.
/// </summary>
/// <remarks>
/// Every case here failed before the issue: the spellings answered <c>no such function</c>, and the clause syntax
/// (<c>RETURNING</c>, <c>WITH [ARRAY] WRAPPER</c>, <c>ON EMPTY</c>, <c>k VALUE v</c>, <c>ABSENT ON NULL</c>,
/// <c>COLUMNS ( â€¦ )</c>) was a parse error. SQLite's own spellings are pinned alongside, in
/// <see cref="SqliteSpellings_StayAnswerableAlongsideTheAnsiOnes"/>: both surfaces answer in the same engine.
/// </remarks>
public sealed class SqlJsonAnsiTests
{
    /// <summary>
    /// <c>JSON_VALUE</c> with its <c>RETURNING</c> data types and the standard's default clauses: a scalar comes back
    /// as its SQL value, a JSON null as SQL NULL, and a missing path as <c>NULL ON EMPTY</c>.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="expected">The value the statement answers.</param>
    [Theory]
    [InlineData("SELECT JSON_VALUE('{\"a\":1}', '$.a' RETURNING INT) AS v", "1")]
    [InlineData("SELECT JSON_VALUE('{\"a\":1}', '$.a') AS v", "1")]
    [InlineData("SELECT JSON_VALUE('{\"a\":\"x\"}', '$.a') AS v", "x")]
    [InlineData("SELECT JSON_VALUE('{\"a\":true}', '$.a') AS v", "True")]
    [InlineData("SELECT JSON_VALUE('{\"a\":null}', '$.a') AS v", "NULL")]
    [InlineData("SELECT JSON_VALUE('{\"a\":1}', '$.b') AS v", "NULL")]
    [InlineData("SELECT JSON_VALUE('{\"a\":\"12\"}', '$.a' RETURNING INT) AS v", "12")]
    [InlineData("SELECT JSON_VALUE('{\"a\":12.75}', '$.a' RETURNING DECIMAL(10, 2)) AS v", "12.75")]
    [InlineData("SELECT JSON_VALUE('{\"a\":12.75}', '$.a' RETURNING INT) AS v", "12")]
    [InlineData("SELECT JSON_VALUE('{\"a\":1}', '$.a' RETURNING VARCHAR(20)) AS v", "1")]
    [InlineData("SELECT JSON_VALUE('{\"a\":\"true\"}', '$.a' RETURNING BOOLEAN) AS v", "True")]
    [InlineData("SELECT JSON_VALUE('{\"a\":1}', 'strict $.a') AS v", "1")]
    public void JsonValue_ReturningAndDefaults_AnswerAsSql2023(string sql, string expected) =>
        Assert.Equal(expected, Scalar(sql));

    /// <summary>
    /// <c>ON EMPTY</c> and <c>ON ERROR</c>: <c>DEFAULT</c> answers its expression, <c>NULL</c> answers NULL, and
    /// <c>ERROR</c> raises. A non-scalar item and text that is not JSON at all are both <c>ON ERROR</c> cases â€” the
    /// standard's rule, not SQLite's <c>malformed JSON</c> exception.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="expected">The value the statement answers.</param>
    [Theory]
    [InlineData("SELECT JSON_VALUE('{\"a\":1}', '$.b' DEFAULT 42 ON EMPTY) AS v", "42")]
    [InlineData("SELECT JSON_VALUE('{\"a\":1}', '$.b' NULL ON EMPTY) AS v", "NULL")]
    [InlineData("SELECT JSON_VALUE('{\"a\":1}', '$.a' ERROR ON EMPTY) AS v", "1")]
    [InlineData("SELECT JSON_VALUE('{\"a\":[1]}', '$.a') AS v", "NULL")]
    [InlineData("SELECT JSON_VALUE('{\"a\":[1]}', '$.a' DEFAULT -1 ON ERROR) AS v", "-1")]
    [InlineData("SELECT JSON_VALUE('', '$.a' DEFAULT 7 ON ERROR) AS v", "7")]
    [InlineData("SELECT JSON_VALUE('not json', '$.a') AS v", "NULL")]
    [InlineData("SELECT JSON_VALUE('{\"a\":\"x\"}', '$.a' RETURNING INT) AS v", "NULL")]
    [InlineData("SELECT JSON_VALUE('{\"a\":[1,2]}', '$.a[*]') AS v", "NULL")]
    public void JsonValue_OnEmptyAndOnError_AnswerAsSql2023(string sql, string expected) =>
        Assert.Equal(expected, Scalar(sql));

    /// <summary><c>ERROR ON EMPTY</c> and <c>ERROR ON ERROR</c> fail the statement, naming the reason.</summary>
    /// <param name="sql">The statement.</param>
    /// <param name="reason">The text the failure names.</param>
    [Theory]
    [InlineData("SELECT JSON_VALUE('{\"a\":1}', '$.b' ERROR ON EMPTY) AS v", "no item is selected at '$.b'")]
    [InlineData("SELECT JSON_VALUE('{\"a\":[1]}', '$.a' ERROR ON ERROR) AS v", "is not a JSON scalar value")]
    [InlineData("SELECT JSON_VALUE('not json', '$.a' ERROR ON ERROR) AS v", "malformed JSON")]
    public void JsonValue_ErrorClauses_FailTheStatement(string sql, string reason)
    {
        var ex = Assert.ThrowsAny<Exception>(() => Scalar(sql));

        Assert.Contains(reason, ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// <c>JSON_QUERY</c>'s wrapper rules: the default <c>WITHOUT ARRAY WRAPPER</c> answers a single object or array,
    /// <c>WITH [ARRAY] WRAPPER</c> always wraps, <c>WITH CONDITIONAL ARRAY WRAPPER</c> wraps only a non-array.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="expected">The value the statement answers.</param>
    [Theory]
    [InlineData("SELECT JSON_QUERY('{\"a\":[1,2]}', '$.a') AS v", "[1,2]")]
    [InlineData("SELECT JSON_QUERY('{\"a\":{\"k\":1}}', '$.a') AS v", "{\"k\":1}")]
    [InlineData("SELECT JSON_QUERY('{\"a\":1}', '$.a') AS v", "NULL")]
    [InlineData("SELECT JSON_QUERY('{\"a\":1}', '$.a' WITH ARRAY WRAPPER) AS v", "[1]")]
    [InlineData("SELECT JSON_QUERY('{\"a\":[1,2]}', '$.a' WITH WRAPPER) AS v", "[[1,2]]")]
    [InlineData("SELECT JSON_QUERY('{\"a\":[1,2]}', '$.a' WITH CONDITIONAL ARRAY WRAPPER) AS v", "[1,2]")]
    [InlineData("SELECT JSON_QUERY('{\"a\":1}', '$.a' WITH CONDITIONAL ARRAY WRAPPER) AS v", "[1]")]
    [InlineData("SELECT JSON_QUERY('{\"a\":[1,2]}', '$.a' WITHOUT ARRAY WRAPPER) AS v", "[1,2]")]
    [InlineData("SELECT JSON_QUERY('{\"a\":[1,2,3]}', '$.a[*]' WITH WRAPPER) AS v", "[1,2,3]")]
    [InlineData("SELECT JSON_QUERY('{\"a\":[1,2,3]}', '$.a[*]') AS v", "NULL")]
    [InlineData("SELECT JSON_QUERY('{\"a\":[1]}', '$.b' DEFAULT '[]' ON EMPTY) AS v", "[]")]
    [InlineData("SELECT JSON_QUERY('{\"a\":1}', '$.a' RETURNING VARCHAR(10)) AS v", "NULL")]
    [InlineData("SELECT JSON_QUERY('bad json', '$.a') AS v", "NULL")]
    public void JsonQuery_WrapperAndEmptyClauses_AnswerAsSql2023(string sql, string expected) =>
        Assert.Equal(expected, Scalar(sql));

    /// <summary><c>JSON_QUERY â€¦ ERROR ON ERROR</c> fails when the item is not an object or an array.</summary>
    [Fact]
    public void JsonQuery_ErrorOnError_FailsOnANonObjectItem()
    {
        var ex = Assert.ThrowsAny<Exception>(
            () => Scalar("SELECT JSON_QUERY('{\"a\":1}', '$.a' ERROR ON ERROR) AS v"));

        Assert.Contains("is not a JSON object or array", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// <c>JSON_EXISTS</c> answers 1 or 0 â€” a JSON null still exists â€” and its <c>ON ERROR</c> clause replaces the 0
    /// the standard defaults to: <c>TRUE</c> answers 1, <c>UNKNOWN</c> answers NULL, <c>ERROR</c> raises.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="expected">The value the statement answers.</param>
    [Theory]
    [InlineData("SELECT JSON_EXISTS('{\"a\":1}', '$.a') AS v", "1")]
    [InlineData("SELECT JSON_EXISTS('{\"a\":1}', '$.b') AS v", "0")]
    [InlineData("SELECT JSON_EXISTS('{\"a\":null}', '$.a') AS v", "1")]
    [InlineData("SELECT JSON_EXISTS('{\"a\":[1,2]}', '$.a[*]') AS v", "1")]
    [InlineData("SELECT JSON_EXISTS('{\"a\":1}', '$.a' FALSE ON ERROR) AS v", "1")]
    [InlineData("SELECT JSON_EXISTS('not json', '$.a') AS v", "0")]
    [InlineData("SELECT JSON_EXISTS('not json', '$.a' TRUE ON ERROR) AS v", "1")]
    [InlineData("SELECT JSON_EXISTS('not json', '$.a' UNKNOWN ON ERROR) AS v", "NULL")]
    [InlineData("SELECT JSON_EXISTS('{\"a\":1}', 'bad path') AS v", "0")]
    public void JsonExists_AnswersExistenceAndOnErrorClause(string sql, string expected) =>
        Assert.Equal(expected, Scalar(sql));

    /// <summary><c>JSON_EXISTS â€¦ ERROR ON ERROR</c> fails on text that is not a JSON document.</summary>
    [Fact]
    public void JsonExists_ErrorOnError_FailsOnMalformedJson()
    {
        var ex = Assert.ThrowsAny<Exception>(
            () => Scalar("SELECT JSON_EXISTS('not json', '$.a' ERROR ON ERROR) AS v"));

        Assert.Contains("malformed JSON", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// <c>JSON_OBJECT</c>'s <c>[KEY] k VALUE v</c> pairs and null clause: <c>NULL ON NULL</c> (the standard's
    /// default) emits JSON <c>null</c> for a NULL value, <c>ABSENT ON NULL</c> omits the pair.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="expected">The value the statement answers.</param>
    [Theory]
    [InlineData("SELECT JSON_OBJECT('a' VALUE 1, 'b' VALUE 2) AS v", "{\"a\":1,\"b\":2}")]
    [InlineData("SELECT JSON_OBJECT(KEY 'a' VALUE 1) AS v", "{\"a\":1}")]
    [InlineData("SELECT JSON_OBJECT('a' VALUE NULL) AS v", "{\"a\":null}")]
    [InlineData("SELECT JSON_OBJECT('a' VALUE 1, 'b' VALUE NULL NULL ON NULL) AS v", "{\"a\":1,\"b\":null}")]
    [InlineData("SELECT JSON_OBJECT('a' VALUE 1, 'b' VALUE NULL ABSENT ON NULL) AS v", "{\"a\":1}")]
    [InlineData("SELECT JSON_OBJECT('a' VALUE NULL ABSENT ON NULL) AS v", "{}")]
    public void JsonObject_ValuePairsAndNullClause_AnswerAsSql2023(string sql, string expected) =>
        Assert.Equal(expected, Scalar(sql));

    /// <summary>
    /// <c>JSON_ARRAY</c>'s values and null clause: <c>NULL ON NULL</c> keeps a NULL as JSON <c>null</c>,
    /// <c>ABSENT ON NULL</c> drops it, and the empty call is the empty array.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="expected">The value the statement answers.</param>
    [Theory]
    [InlineData("SELECT JSON_ARRAY(1, 2, 3) AS v", "[1,2,3]")]
    [InlineData("SELECT JSON_ARRAY(1, NULL, 2) AS v", "[1,null,2]")]
    [InlineData("SELECT JSON_ARRAY(1, NULL, 2 NULL ON NULL) AS v", "[1,null,2]")]
    [InlineData("SELECT JSON_ARRAY(1, NULL, 2 ABSENT ON NULL) AS v", "[1,2]")]
    [InlineData("SELECT JSON_ARRAY(NULL ABSENT ON NULL) AS v", "[]")]
    [InlineData("SELECT JSON_ARRAY() AS v", "[]")]
    [InlineData("SELECT JSON_OBJECT() AS v", "{}")]
    public void JsonArray_NullClause_AnswersAsSql2023(string sql, string expected) =>
        Assert.Equal(expected, Scalar(sql));

    /// <summary>
    /// <c>JSON_ARRAYAGG</c> over a table: the group's values in row order, the call's own <c>ORDER BY</c> sorting
    /// them first, <c>ABSENT ON NULL</c> dropping NULLs, <c>DISTINCT</c> keeping one copy, and an empty group
    /// answering the empty array.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="expected">The JSON text the aggregate answers.</param>
    [Theory]
    [InlineData("SELECT JSON_ARRAYAGG(id) AS v FROM t", "[1,2,3]")]
    [InlineData("SELECT JSON_ARRAYAGG(id ORDER BY id DESC) AS v FROM t", "[3,2,1]")]
    [InlineData("SELECT JSON_ARRAYAGG(v) AS v FROM t", "[1,null,2]")]
    [InlineData("SELECT JSON_ARRAYAGG(v ABSENT ON NULL) AS v FROM t", "[1,2]")]
    [InlineData("SELECT JSON_ARRAYAGG(id) AS v FROM t WHERE id > 9", "[]")]
    [InlineData("SELECT JSON_ARRAYAGG(DISTINCT grp) AS v FROM t", "[1,2]")]
    [InlineData("SELECT JSON_ARRAYAGG(id ORDER BY id) AS v FROM t WHERE grp = 1", "[1,2]")]
    public void JsonArrayAgg_OrdersAndSkipsNullsAsSql2023(string sql, string expected)
    {
        using var host = new DialectProfileTestHost("SCDB_JsonArrayAgg", "arrayagg");
        var db = host.Open(SqlDialectKind.Native, singleFile: false);
        try
        {
            CreateJsonTable(db);

            Assert.Equal(expected, Scalar(db, sql));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// <c>JSON_OBJECTAGG(k VALUE v)</c> over a table, in row order, with the call's own <c>ORDER BY</c> and the
    /// <c>ABSENT ON NULL</c> clause.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="expected">The JSON text the aggregate answers.</param>
    [Theory]
    [InlineData("SELECT JSON_OBJECTAGG(name VALUE id) AS v FROM t", "{\"a\":1,\"b\":2,\"c\":3}")]
    [InlineData("SELECT JSON_OBJECTAGG(KEY name VALUE id ORDER BY id DESC) AS v FROM t", "{\"c\":3,\"b\":2,\"a\":1}")]
    [InlineData("SELECT JSON_OBJECTAGG(name VALUE v ABSENT ON NULL) AS v FROM t", "{\"a\":1,\"c\":2}")]
    [InlineData("SELECT JSON_OBJECTAGG(name VALUE v) AS v FROM t", "{\"a\":1,\"b\":null,\"c\":2}")]
    public void JsonObjectAgg_AnswersPairsInRowOrder(string sql, string expected)
    {
        using var host = new DialectProfileTestHost("SCDB_JsonObjectAgg", "objectagg");
        var db = host.Open(SqlDialectKind.Native, singleFile: false);
        try
        {
            CreateJsonTable(db);

            Assert.Equal(expected, Scalar(db, sql));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// SQL:2023's key rules of <c>JSON_OBJECTAGG</c>, pinned: a NULL key is an exception, and a duplicated key keeps
    /// the last value at the position of the first appearance.
    /// </summary>
    [Fact]
    public void JsonObjectAgg_PinsTheNullKeyAndDuplicateKeyRules()
    {
        using var host = new DialectProfileTestHost("SCDB_JsonObjectAggKeys", "objectaggkeys");
        var db = host.Open(SqlDialectKind.Native, singleFile: false);
        try
        {
            db.ExecuteSQL("CREATE TABLE keys (k TEXT, v INTEGER)");
            db.ExecuteSQL("INSERT INTO keys (k, v) VALUES (NULL, 1)");
            var ex = Assert.ThrowsAny<Exception>(
                () => db.ExecuteQuery("SELECT JSON_OBJECTAGG(k VALUE v) AS v FROM keys"));
            Assert.Contains("key must not be NULL", ex.Message, StringComparison.Ordinal);

            db.ExecuteSQL("DELETE FROM keys");
            db.ExecuteSQL("INSERT INTO keys (k, v) VALUES ('a', 1), ('b', 2), ('a', 3)");
            Assert.Equal("{\"a\":3,\"b\":2}", Scalar(db, "SELECT JSON_OBJECTAGG(k VALUE v) AS v FROM keys"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// <c>JSON_TABLE(doc, path COLUMNS ( â€¦ ))</c> declares its columns inside the call: <c>PATH</c> value columns,
    /// <c>FOR ORDINALITY</c>, and <c>EXISTS PATH</c>, over the rows the table's own path selects.
    /// </summary>
    [Fact]
    public void JsonTable_PathOrdinalityAndExistsColumns_AnswerRows()
    {
        using var host = new DialectProfileTestHost("SCDB_JsonTable", "jsontable");
        var db = host.Open(SqlDialectKind.Native, singleFile: false);
        try
        {
            const string doc = "{\"items\":[{\"id\":1,\"tags\":[\"a\"]},{\"id\":2}]}";

            Assert.Equal(["1", "2"], Column(db, SimpleJsonTable(doc), "id"));
            Assert.Equal(["1", "2"], Column(db, SimpleJsonTable(doc), "ord"));

            var exists = db.ExecuteQuery(
                $"SELECT id, has_tags FROM JSON_TABLE('{doc}', '$.items[*]' COLUMNS " +
                "(id INT PATH '$.id', has_tags INT EXISTS PATH '$.tags'))");
            Assert.Equal(["1", "0"], [.. exists.Select(row => Text(row["has_tags"]))]);

            // A column whose path selects nothing, or a value its type cannot hold, answers NULL for that row.
            var missing = db.ExecuteQuery(
                $"SELECT id, missing FROM JSON_TABLE('{doc}', '$.items[*]' COLUMNS " +
                "(id INT PATH '$.id', missing INT PATH '$.nope'))");
            Assert.Equal(["NULL", "NULL"], [.. missing.Select(row => Text(row["missing"]))]);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// <c>NESTED PATH</c> answers SQL:2023's rows: one row per item the nested path selects, the parent's columns
    /// repeated, and one NULL-padded row when the nested path selects nothing.
    /// </summary>
    [Fact]
    public void JsonTable_NestedPath_AnswersSql2023Rows()
    {
        using var host = new DialectProfileTestHost("SCDB_JsonTableNested", "jsontablenested");
        var db = host.Open(SqlDialectKind.Native, singleFile: false);
        try
        {
            const string doc = "{\"items\":[{\"id\":1,\"tags\":[\"a\",\"b\"]},{\"id\":2,\"tags\":[]}]}";

            var rows = db.ExecuteQuery(NestedJsonTable(doc));

            Assert.Equal(["1", "1", "2"], Column(rows, "id"));
            Assert.Equal(["a", "b", "NULL"], Column(rows, "tag"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// A malformed document is <c>EMPTY ON ERROR</c> by default â€” no rows â€” and <c>ERROR ON ERROR</c> fails the
    /// statement; a path that selects nothing is no rows and never an error.
    /// </summary>
    [Fact]
    public void JsonTable_MalformedDocument_AnswersEmptyOnErrorByDefault()
    {
        using var host = new DialectProfileTestHost("SCDB_JsonTableError", "jsontableerror");
        var db = host.Open(SqlDialectKind.Native, singleFile: false);
        try
        {
            Assert.Empty(db.ExecuteQuery(SimpleJsonTable("not json")));
            Assert.Empty(db.ExecuteQuery(SimpleJsonTable("{\"items\":[]}")));

            var ex = Assert.ThrowsAny<Exception>(
                () => db.ExecuteQuery(SimpleJsonTable("not json")[..^1] + " ERROR ON ERROR)"));
            Assert.Contains("malformed JSON", ex.Message, StringComparison.Ordinal);

            var rows = db.ExecuteQuery(
                "SELECT id FROM JSON_TABLE('{\"items\":[{\"id\":7}]}', '$.items[*]' " +
                "COLUMNS (id INT PATH '$.id') EMPTY ON ERROR) AS jt WHERE id = 7");
            Assert.Equal(["7"], Column(rows, "id"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// The SQLite spellings stay answerable alongside the ANSI ones in the same engine: <c>json_object</c>/
    /// <c>json_array</c> comma pairs, <c>json_extract</c>, <c>json_group_array</c> over <c>json_each</c> and the
    /// <c>IS JSON</c> predicate.
    /// </summary>
    [Fact]
    public void SqliteSpellings_StayAnswerableAlongsideTheAnsiOnes()
    {
        using var host = new DialectProfileTestHost("SCDB_JsonSqliteAlongside", "jsonalongside");
        var db = host.Open(SqlDialectKind.Native, singleFile: false);
        try
        {
            Assert.Equal("{\"a\":1}", Scalar(db, "SELECT json_object('a', 1) AS v"));
            Assert.Equal("[1,null]", Scalar(db, "SELECT json_array(1, NULL) AS v"));
            Assert.Equal("1", Scalar(db, "SELECT json_extract('{\"a\":1}', '$.a') AS v"));
            Assert.Equal("1", Scalar(db, "SELECT json_valid('{\"a\":1}') AS v"));
            Assert.Equal("object", Scalar(db, "SELECT json_type('{\"a\":1}') AS v"));
            Assert.Equal("a", Scalar(db, "SELECT key AS v FROM json_each('{\"a\":1}')"));
            Assert.Equal("1", Scalar(db, "SELECT '{\"a\":1}' IS JSON AS v"));
            Assert.Equal("[1]", Scalar(db, "SELECT json_group_array(value) AS v FROM json_each('{\"a\":1}')"));
            Assert.Equal("{\"a\":1}", Scalar(db, "SELECT json_object('a' VALUE 1) AS v"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    /// <summary>The ANSI query functions work over a table's columns, in a projection, a WHERE and an ORDER BY.</summary>
    [Fact]
    public void AnsiJsonFunctions_WorkOverColumns()
    {
        using var host = new DialectProfileTestHost("SCDB_JsonAnsiColumns", "ansicolumns");
        var db = host.Open(SqlDialectKind.Native, singleFile: false);
        try
        {
            db.ExecuteSQL("CREATE TABLE docs (id INTEGER, doc TEXT)");
            db.ExecuteSQL("INSERT INTO docs (id, doc) VALUES (1, '{\"a\":1,\"o\":{\"k\":2}}'), (2, '{\"a\":\"x\"}')");

            Assert.Equal(["1"], Column(db, "SELECT id FROM docs WHERE JSON_VALUE(doc, '$.a' RETURNING INT) = 1", "id"));
            Assert.Equal(
                ["{\"k\":2}", "NULL"],
                Column(db, "SELECT JSON_QUERY(doc, '$.o') AS o FROM docs ORDER BY id", "o"));
            Assert.Equal(
                ["1", "NULL"],
                Column(db, "SELECT JSON_VALUE(doc, '$.a' RETURNING INT) AS a FROM docs ORDER BY id", "a"));
            Assert.Equal(
                ["1", "0"],
                Column(db, "SELECT JSON_EXISTS(doc, '$.o') AS e FROM docs ORDER BY id", "e"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    /// <summary>One value as the tests compare it: SQL NULL (or a stored <see cref="DBNull"/>) is <c>NULL</c>.</summary>
    /// <param name="value">The value a row holds.</param>
    /// <returns>The value as text.</returns>
    private static string Text(object? value) =>
        value is null or DBNull ? "NULL" : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "NULL";

    /// <summary>The <c>JSON_TABLE</c> source with a value column and an ordinality column.</summary>
    /// <param name="doc">The document.</param>
    /// <returns>The statement.</returns>
    private static string SimpleJsonTable(string doc) =>
        $"SELECT id, ord FROM JSON_TABLE('{doc}', '$.items[*]' " +
        "COLUMNS (id INT PATH '$.id', ord FOR ORDINALITY))";

    /// <summary>The <c>JSON_TABLE</c> source with a <c>NESTED PATH</c> clause.</summary>
    /// <param name="doc">The document.</param>
    /// <returns>The statement.</returns>
    private static string NestedJsonTable(string doc) =>
        $"SELECT id, tag FROM JSON_TABLE('{doc}', '$.items[*]' " +
        "COLUMNS (id INT PATH '$.id', NESTED PATH '$.tags[*]' COLUMNS (tag TEXT PATH '$')))";

    /// <summary>The seed table of the aggregate cases: ids 1-3, one NULL value, two groups.</summary>
    /// <param name="db">The database.</param>
    private static void CreateJsonTable(IDatabase db)
    {
        db.ExecuteSQL("CREATE TABLE t (id INTEGER, grp INTEGER, name TEXT, v INTEGER)");
        db.ExecuteSQL("INSERT INTO t (id, grp, name, v) VALUES (1, 1, 'a', 1), (2, 1, 'b', NULL), (3, 2, 'c', 2)");
    }

    /// <summary>Runs a statement against a fresh Native database and answers its single row's <c>v</c> column.</summary>
    /// <param name="sql">The statement.</param>
    /// <returns>The value as text, <c>NULL</c> for SQL NULL.</returns>
    private static string Scalar(string sql)
    {
        using var host = new DialectProfileTestHost("SCDB_JsonAnsiScalar", "ansiscalar");
        var db = host.Open(SqlDialectKind.Native, singleFile: false);
        try
        {
            return Scalar(db, sql);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    /// <summary>Runs a statement and answers its single row's <c>v</c> column.</summary>
    /// <param name="db">The database.</param>
    /// <param name="sql">The statement.</param>
    /// <returns>The value as text, <c>NULL</c> for SQL NULL.</returns>
    private static string Scalar(IDatabase db, string sql)
    {
        var rows = db.ExecuteQuery(sql);
        var row = Assert.Single(rows);
        return Text(row["v"]);
    }

    /// <summary>Runs a statement and answers one column of every row, as text.</summary>
    /// <param name="db">The database.</param>
    /// <param name="sql">The statement.</param>
    /// <param name="column">The column to read.</param>
    /// <returns>The column's values, in row order.</returns>
    private static string[] Column(IDatabase db, string sql, string column) =>
        Column(db.ExecuteQuery(sql), column);

    /// <summary>Answers one column of every row, as text.</summary>
    /// <param name="rows">The rows.</param>
    /// <param name="column">The column to read.</param>
    /// <returns>The column's values, in row order.</returns>
    private static string[] Column(IEnumerable<Dictionary<string, object>> rows, string column) =>
        [.. rows.Select(row => Text(row[column]))];
}
