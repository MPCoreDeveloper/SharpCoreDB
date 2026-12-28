// <copyright file="JsonPathIndexTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Schema;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// SQL/JSON tier 4 (issue #957): the JSON path index — <c>CREATE JSON INDEX name ON table(column) FOR ('$.path')</c> —
/// and the declared <c>json</c> column type.
/// <para>
/// The declaration is pinned on both storage layouts (directory and single-file): it is catalogued, reported by
/// <c>information_schema.indexes</c> as <c>JSON</c> with its path, survives a reopen and is dropped by
/// <c>DROP INDEX</c>. Index <em>usage</em> is asserted through the #933 usage counters (a lookup moves the index's
/// <c>seeks</c>; a predicate on another path leaves them at zero), and the maintenance cases prove the index keeps
/// answering exactly across insert, update and delete.
/// </para>
/// </summary>
public sealed class JsonPathIndexTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_JsonIndex_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    public JsonPathIndexTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public static TheoryData<string> Modes => new() { "directory", "single-file" };

    public void Dispose()
    {
        foreach (var db in this._opened)
        {
            try
            {
                (db as IDisposable)?.Dispose();
            }
            catch (Exception)
            {
                // A database that is already closed is not a test failure.
            }
        }

        try
        {
            if (Directory.Exists(this._root))
            {
                Directory.Delete(this._root, true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of a temp directory.
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void CreateJsonIndex_InfoSchemaReportsJsonWithPath_AndAReopenKeepsIt(string mode)
    {
        var path = Path.Combine(this._root, "catalogue_" + mode);
        var db = Open(mode, path);
        CreateDocs(db);
        db.ExecuteSQL("CREATE JSON INDEX ix_docs_ab ON docs(doc) FOR ('$.a.b')");

        var before = Assert.Single(JsonIndexRows(db));
        Assert.Equal("JSON", Convert.ToString(before["index_type"]));
        Assert.Equal("$.a.b", Convert.ToString(before["index_path"]));
        Assert.Equal("doc", Convert.ToString(before["column_name"]));
        Assert.Equal("NO", Convert.ToString(before["is_unique"]));

        db.Flush();
        (db as IDisposable)?.Dispose();
        this._opened.Remove(db);

        var reopened = Open(mode, path);
        var after = Assert.Single(JsonIndexRows(reopened));
        Assert.Equal("JSON", Convert.ToString(after["index_type"]));
        Assert.Equal("$.a.b", Convert.ToString(after["index_path"]));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void CreateJsonIndex_EfCoreSpelling_WithBracketsAndUnicodePath_IsDeclared(string mode)
    {
        var db = Open(mode, Path.Combine(this._root, "ef_" + mode));
        CreateDocs(db);

        db.ExecuteSQL("CREATE JSON INDEX [IX_docs_city] ON [docs]([doc]) FOR (N'$.address.city')");

        var row = Assert.Single(JsonIndexRows(db));
        Assert.Equal("IX_docs_city", Convert.ToString(row["index_name"]));
        Assert.Equal("$.address.city", Convert.ToString(row["index_path"]));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void DropIndex_DropsAJsonPathIndex_AndTheQueryStillAnswers(string mode)
    {
        var db = Open(mode, Path.Combine(this._root, "drop_" + mode));
        CreateDocs(db);
        db.ExecuteSQL("CREATE JSON INDEX ix_docs_ab ON docs(doc) FOR ('$.a.b')");

        db.ExecuteSQL("DROP INDEX ix_docs_ab");

        Assert.Empty(JsonIndexRows(db));
        var rows = db.ExecuteQuery("SELECT id FROM docs WHERE json_extract(doc, '$.a.b') = 42 ORDER BY id");
        Assert.Equal([1L, 3L], rows.ConvertAll(row => Convert.ToInt64(row["id"])));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void CreateJsonIndex_IFNOTEXISTS_IsANoOpForTheSameName(string mode)
    {
        var db = Open(mode, Path.Combine(this._root, "ifnotexists_" + mode));
        CreateDocs(db);
        db.ExecuteSQL("CREATE JSON INDEX ix_docs_ab ON docs(doc) FOR ('$.a.b')");
        db.ExecuteSQL("CREATE JSON INDEX IF NOT EXISTS ix_docs_ab ON docs(doc) FOR ('$.a.b')");

        Assert.Single(JsonIndexRows(db));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("page-based")]
    public void Select_JsonPathEquality_UsesTheIndex_AndAnotherPathScans(string mode)
    {
        var db = Open(mode, Path.Combine(this._root, "usage_" + mode));
        CreateDocs(db);
        db.ExecuteSQL("CREATE JSON INDEX ix_docs_ab ON docs(doc) FOR ('$.a.b')");

        // The tier-0 function spelling: json_extract(doc, '$.a.b') = 42.
        var hits = db.ExecuteQuery("SELECT id FROM docs WHERE json_extract(doc, '$.a.b') = 42 ORDER BY id");
        Assert.Equal([1L, 3L], hits.ConvertAll(row => Convert.ToInt64(row["id"])));
        var usage = Usage(db)["ix_docs_ab"];
        Assert.True(usage.Seeks >= 1, "the json_extract predicate is answered from the JSON path index");
        Assert.True(usage.RowsReturned >= 2);

        // A predicate on a path the index does not cover scans: the counters do not move and the answer is still right.
        var otherPath = db.ExecuteQuery("SELECT id FROM docs WHERE json_extract(doc, '$.a.c') = 7 ORDER BY id");
        Assert.Equal([2L], otherPath.ConvertAll(row => Convert.ToInt64(row["id"])));
        Assert.Equal(usage.Seeks, Usage(db)["ix_docs_ab"].Seeks);

        // The equality with the constant on the left is the same predicate.
        var reversed = db.ExecuteQuery("SELECT id FROM docs WHERE 42 = json_extract(doc, '$.a.b') ORDER BY id");
        Assert.Equal([1L, 3L], reversed.ConvertAll(row => Convert.ToInt64(row["id"])));
        Assert.True(Usage(db)["ix_docs_ab"].Seeks > usage.Seeks, "the reversed equality is answered from the index too");

        // A query whose index is absent answers the same rows: the scan is the fallback, never a wrong answer.
        db.ExecuteSQL("DROP INDEX ix_docs_ab");
        Assert.Equal([1L, 3L], Ids(db, 42));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void JsonPathIndex_StaysExact_AcrossInsertUpdateAndDelete(string mode)
    {
        var db = Open(mode, Path.Combine(this._root, "maintain_" + mode));
        CreateDocs(db);
        db.ExecuteSQL("CREATE JSON INDEX ix_docs_ab ON docs(doc) FOR ('$.a.b')");

        // Seeded rows 1 and 3 hold 42 at the path, row 2 holds 7.
        Assert.Equal([1L, 3L], Ids(db, 42));

        // A row whose path value changes moves in the index: row 1 leaves the 42 bucket and joins the 7 bucket.
        db.ExecuteSQL("UPDATE docs SET doc = '{\"a\":{\"b\":7}}' WHERE id = 1");
        Assert.Equal([3L], Ids(db, 42));
        Assert.Equal([1L, 2L], Ids(db, 7));

        // An insert joins its bucket, and a delete leaves it.
        db.ExecuteSQL("INSERT INTO docs (id, doc) VALUES (4, '{\"a\":{\"b\":42}}')");
        Assert.Equal([3L, 4L], Ids(db, 42));

        db.ExecuteSQL("DELETE FROM docs WHERE id = 3");
        Assert.Equal([4L], Ids(db, 42));

        // A row whose document has no such path is in no bucket, and the query on it answers nothing.
        db.ExecuteSQL("INSERT INTO docs (id, doc) VALUES (5, '{\"a\":{}}')");
        Assert.Equal([4L], Ids(db, 42));
    }

    [Fact]
    public void JsonPathIndex_IsRebuiltOnOpen_AndAnswersAfterAReopen()
    {
        var path = Path.Combine(this._root, "reopen_usage");
        var db = Open("directory", path);
        CreateDocs(db);
        db.ExecuteSQL("CREATE JSON INDEX ix_docs_ab ON docs(doc) FOR ('$.a.b')");
        db.Flush();
        (db as IDisposable)?.Dispose();
        this._opened.Remove(db);

        var reopened = Open("directory", path);
        Assert.Equal([1L, 3L], Ids(reopened, 42));
        Assert.True(Usage(reopened)["ix_docs_ab"].Seeks >= 1, "the rebuilt index answered the lookup");
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void JsonColumn_RefusesMalformedJsonOnWrite_AndReportsTheDeclaredType(string mode)
    {
        var path = Path.Combine(this._root, "jsontype_" + mode);
        var db = Open(mode, path);
        db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, doc json)");

        var column = Assert.Single(db.ExecuteQuery(
            "SELECT column_name, data_type FROM information_schema.columns WHERE table_name = 'docs' AND column_name = 'doc'"));
        Assert.Equal("json", Convert.ToString(column["data_type"]));

        db.ExecuteSQL("INSERT INTO docs (id, doc) VALUES (1, '{\"a\":{\"b\":42}}')");

        var refused = Assert.ThrowsAny<Exception>(
            () => db.ExecuteSQL("INSERT INTO docs (id, doc) VALUES (2, '{\"a\":')"));
        Assert.Contains("malformed JSON", refused.Message, StringComparison.OrdinalIgnoreCase);

        // The value round-trips as text and the declaration round-trips through sqlite_master.
        var stored = Assert.Single(db.ExecuteQuery("SELECT doc FROM docs WHERE id = 1"));
        Assert.Equal("{\"a\":{\"b\":42}}", Convert.ToString(stored["doc"]));
        var ddl = Assert.Single(db.ExecuteQuery("SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'docs'"));
        Assert.Contains("doc json", Convert.ToString(ddl["sql"]), StringComparison.OrdinalIgnoreCase);

        db.Flush();
        (db as IDisposable)?.Dispose();
        this._opened.Remove(db);

        var reopened = Open(mode, path);
        var after = Assert.Single(reopened.ExecuteQuery(
            "SELECT data_type FROM information_schema.columns WHERE table_name = 'docs' AND column_name = 'doc'"));
        Assert.Equal("json", Convert.ToString(after["data_type"]));
        var refusedAfterReopen = Assert.ThrowsAny<Exception>(
            () => reopened.ExecuteSQL("UPDATE docs SET doc = 'not json' WHERE id = 1"));
        Assert.Contains("malformed JSON", refusedAfterReopen.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CreateJsonIndex_RefusesAnUnsupportedStatement_ByItsName()
    {
        var db = Open("directory", Path.Combine(this._root, "refusals"));
        CreateDocs(db);

        var missingColumn = Assert.ThrowsAny<Exception>(
            () => db.ExecuteSQL("CREATE JSON INDEX ix_missing ON docs(nosuch) FOR ('$.a')"));
        Assert.Contains("nosuch", missingColumn.Message, StringComparison.Ordinal);

        var badPath = Assert.ThrowsAny<Exception>(
            () => db.ExecuteSQL("CREATE JSON INDEX ix_bad_path ON docs(doc) FOR ('a.b')"));
        Assert.Contains("JSON path error", badPath.Message, StringComparison.Ordinal);

        var wildcard = Assert.ThrowsAny<Exception>(
            () => db.ExecuteSQL("CREATE JSON INDEX ix_wildcard ON docs(doc) FOR ('$.a[*]')"));
        Assert.Contains("more than one element", wildcard.Message, StringComparison.Ordinal);

        var unique = Assert.ThrowsAny<Exception>(
            () => db.ExecuteSQL("CREATE UNIQUE JSON INDEX ix_unique ON docs(doc) FOR ('$.a')"));
        Assert.Contains("CREATE UNIQUE JSON INDEX", unique.Message, StringComparison.Ordinal);

        var composite = Assert.ThrowsAny<Exception>(
            () => db.ExecuteSQL("CREATE JSON INDEX ix_two ON docs(doc) FOR ('$.a', '$.b')"));
        Assert.Contains("one path per index", composite.Message, StringComparison.Ordinal);

        // Nothing was registered by any of the refused statements.
        Assert.Empty(JsonIndexRows(db));
    }

    /// <summary>A table whose <c>doc</c> column holds JSON documents: rows 1 and 3 have 42 at <c>$.a.b</c>, row 2 has 7.</summary>
    private static void CreateDocs(IDatabase db)
    {
        db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, doc TEXT)");
        db.ExecuteSQL("INSERT INTO docs (id, doc) VALUES (1, '{\"a\":{\"b\":42}}')");
        db.ExecuteSQL("INSERT INTO docs (id, doc) VALUES (2, '{\"a\":{\"b\":7,\"c\":7}}')");
        db.ExecuteSQL("INSERT INTO docs (id, doc) VALUES (3, '{\"a\":{\"b\":42}}')");
    }

    /// <summary>The ids of the rows whose <c>$.a.b</c> equals <paramref name="value"/>, in id order.</summary>
    private static List<long> Ids(IDatabase db, long value)
    {
        var rows = db.ExecuteQuery($"SELECT id FROM docs WHERE json_extract(doc, '$.a.b') = {value} ORDER BY id");
        return rows.ConvertAll(row => Convert.ToInt64(row["id"]));
    }

    /// <summary>The <c>information_schema.indexes</c> rows of the table's <c>JSON</c> indexes.</summary>
    private static List<Dictionary<string, object>> JsonIndexRows(IDatabase db) =>
        db.ExecuteQuery(
            "SELECT index_name, column_name, index_type, is_unique, index_path FROM information_schema.indexes " +
            "WHERE table_name = 'docs' AND index_type = 'JSON'");

    /// <summary>The usage counters of the table's indexes, by index name (issue #933 surfaces).</summary>
    private static Dictionary<string, (long Seeks, long Scans, long RowsReturned)> Usage(IDatabase db)
    {
        var usage = new Dictionary<string, (long, long, long)>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in db.ExecuteQuery(
            "SELECT index_name, seeks, scans, rows_returned FROM information_schema.index_usage WHERE table_name = 'docs'"))
        {
            usage[Convert.ToString(row["index_name"])!] = (
                Convert.ToInt64(row["seeks"]),
                Convert.ToInt64(row["scans"]),
                Convert.ToInt64(row["rows_returned"]));
        }

        return usage;
    }

    private IDatabase Open(string mode, string path)
    {
        var db = mode == "single-file"
            ? _factory.CreateWithOptions(path, "pw", DatabaseOptions.CreateSingleFileDefault())
            : _factory.Create(path, "pw");

        this._opened.Add(db);
        return db;
    }
}
