// <copyright file="SimpleSelectProjectionTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// The one-column projection of the simple point-lookup fast path (session 133).
/// <para>
/// <c>SELECT id FROM t WHERE id = @p</c> used to go through the general <c>ProjectColumns</c>, which parses
/// the select list on every read (probe: 5.7 µs and 2.9 KB per read against 4.2 µs and 0.9 KB for
/// <c>SELECT *</c>). A plain bare column is now copied by a one-column projection that mirrors
/// <c>ProjectColumns</c> for that shape: the output key is the identifier, NULL becomes <see cref="DBNull"/>,
/// a column the row does not have throws "no such column: x", and non-bare tokens (quoted, qualified,
/// wildcard, aliased) keep the general path. These tests pin both routes and their parity.
/// </para>
/// </summary>
public sealed class SimpleSelectProjectionTests : IAsyncDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly List<IDatabase> _dbs = [];
    private readonly List<string> _paths = [];

    public SimpleSelectProjectionTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var db in _dbs)
        {
            await db.DisposeAsync();
        }

        foreach (var path in _paths)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, true);
                }
            }
            catch
            {
                // Ignore cleanup errors.
            }
        }
    }

    private IDatabase CreateSeeded()
    {
        var path = Path.Combine(Path.GetTempPath(), $"SCDB_SimpleProjection_{Guid.NewGuid():N}");
        _paths.Add(path);
        var db = _factory.Create(path, "simple-projection-test-password");
        _dbs.Add(db);
        db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, name TEXT, email TEXT)");
        db.ExecuteSQL("INSERT INTO docs (id, name, email) VALUES (1, 'ann', 'a@x')");
        db.ExecuteSQL("INSERT INTO docs (id, name, email) VALUES (2, 'bob', NULL)");
        return db;
    }

    private static List<Dictionary<string, object>> Query(IDatabase db, string sql, long id) =>
        db.ExecuteQuery(sql, new Dictionary<string, object?> { ["@id"] = id });

    /// <summary>A bare text column projects to a single-key row holding its value.</summary>
    [Fact]
    public void SelectBareColumn_ByPointLookup_ReturnsOnlyThatColumn()
    {
        var db = CreateSeeded();

        var rows = Query(db, "SELECT name FROM docs WHERE id = @id", 1);

        var row = Assert.Single(rows);
        Assert.Equal(["name"], row.Keys);
        Assert.Equal("ann", row["name"]?.ToString());
    }

    /// <summary>A bare primary-key column projects its value, and SQL NULL comes back as DBNull.</summary>
    [Fact]
    public void SelectBarePrimaryKeyAndNullColumn_ByPointLookup_ReturnValueAndDBNull()
    {
        var db = CreateSeeded();

        var idRow = Assert.Single(Query(db, "SELECT id FROM docs WHERE id = @id", 1));
        Assert.Equal(["id"], idRow.Keys);
        Assert.Equal(1L, Convert.ToInt64(idRow["id"], CultureInfo.InvariantCulture));

        var nullRow = Assert.Single(Query(db, "SELECT email FROM docs WHERE id = @id", 2));
        Assert.Equal(["email"], nullRow.Keys);
        Assert.Same(DBNull.Value, nullRow["email"]);
    }

    /// <summary>A column the row does not have still throws the SQLite-style "no such column" error.</summary>
    [Fact]
    public void SelectMissingColumn_ByPointLookup_ThrowsNoSuchColumn()
    {
        var db = CreateSeeded();

        var ex = Assert.Throws<InvalidOperationException>(
            () => Query(db, "SELECT nope FROM docs WHERE id = @id", 1));
        Assert.Equal("no such column: nope", ex.Message);
    }

    /// <summary>
    /// Non-bare tokens keep the general select-list projection: a quoted column still projects under its
    /// bare name, and <c>SELECT *</c> still returns the whole row.
    /// </summary>
    [Fact]
    public void SelectQuotedColumnAndStar_KeepTheGeneralProjection()
    {
        var db = CreateSeeded();

        var quoted = Assert.Single(Query(db, "SELECT \"name\" FROM docs WHERE id = @id", 1));
        Assert.Equal(["name"], quoted.Keys);
        Assert.Equal("ann", quoted["name"]?.ToString());

        var star = Assert.Single(Query(db, "SELECT * FROM docs WHERE id = @id", 1));
        Assert.Equal(3, star.Count);
        Assert.Equal("ann", star["name"]?.ToString());
    }
}
