// <copyright file="JsonLiteralInsertTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System.Globalization;
using Microsoft.Extensions.DependencyInjection;

/// <summary>
/// A double quote inside a single-quoted literal is an ordinary character — SQLite's rule, and the one the
/// parser has to follow for the values applications actually store: JSON arrays (tags), JSON objects
/// (metadata) and event payloads.
/// <para>
/// Found on 2026-12-03 by <c>SharpCoreDB.Benchmarks</c>: the BLite CRUD scenario failed on a 10-column
/// INSERT whose <c>tags</c> and <c>metadata</c> columns hold JSON, with
/// <em>"Column count mismatch in INSERT INTO 'documents': VALUES tuple 0 produced 11 values but 10 can be
/// consumed"</em>. Ten columns produced eleven values, so one comma inside a JSON literal was taken as a
/// tuple separator.
/// </para>
/// </summary>
public sealed class JsonLiteralInsertTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _path;

    public JsonLiteralInsertTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _path = Path.Combine(Path.GetTempPath(), $"SCDB_JsonLiteral_{Guid.NewGuid():N}");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_path))
            {
                Directory.Delete(_path, true);
            }
        }
        catch (IOException)
        {
            // Best effort: a locked temp file must not fail the suite.
        }
    }

    /// <summary>
    /// The whole literal must reach its column: a JSON array or object carries both commas and double
    /// quotes, and neither may end the literal or split the tuple.
    /// </summary>
    [Theory]
    [InlineData("[\"important\",\"draft\"]", "{\"department\":3,\"level\":4}")]
    [InlineData("{\"a\":1}", "{\"note\":\"a,b\"}")]
    [InlineData("[]", "{}")]
    [InlineData("[\"x\",\"y\",\"z\"]", "{\"k1\":1,\"k2\":2,\"k3\":3}")]
    public void Insert_JsonInSingleQuotedLiteral_StoresTheWholeValue(string tags, string metadata)
    {
        using var db = OpenDatabase();
        db.ExecuteSQL("CREATE TABLE docs (id INTEGER, tags TEXT, metadata TEXT)");

        db.ExecuteSQL($"INSERT INTO docs (id, tags, metadata) VALUES (1, '{tags}', '{metadata}')");

        var rows = db.ExecuteQuery("SELECT id, tags, metadata FROM docs");
        var row = Assert.Single(rows);
        Assert.Equal(tags, Convert.ToString(row["tags"], CultureInfo.InvariantCulture));
        Assert.Equal(metadata, Convert.ToString(row["metadata"], CultureInfo.InvariantCulture));
    }

    /// <summary>The same rule on the UPDATE path, which builds its own literal list.</summary>
    [Fact]
    public void Update_JsonInSingleQuotedLiteral_StoresTheWholeValue()
    {
        const string tags = "[\"important\",\"draft\"]";
        const string metadata = "{\"department\":3,\"level\":4}";

        using var db = OpenDatabase();
        db.ExecuteSQL("CREATE TABLE docs (id INTEGER, tags TEXT, metadata TEXT)");
        db.ExecuteSQL("INSERT INTO docs (id, tags, metadata) VALUES (1, '[]', '{}')");

        db.ExecuteSQL($"UPDATE docs SET tags='{tags}', metadata='{metadata}' WHERE id=1");

        var rows = db.ExecuteQuery("SELECT tags, metadata FROM docs");
        var row = Assert.Single(rows);
        Assert.Equal(tags, Convert.ToString(row["tags"], CultureInfo.InvariantCulture));
        Assert.Equal(metadata, Convert.ToString(row["metadata"], CultureInfo.InvariantCulture));
    }

    private Database OpenDatabase() => (Database)_factory.Create(
        _path,
        "pw",
        isReadOnly: false,
        config: new DatabaseConfig { NoEncryptMode = true });
}
