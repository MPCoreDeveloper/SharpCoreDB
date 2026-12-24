// <copyright file="DeleteAliasTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

namespace SharpCoreDB.Tests;

/// <summary>
/// Issue #908: a <c>DELETE</c> that gives the table a row alias (<c>DELETE FROM t AS a WHERE a.id = 1</c>, what EF
/// Core's <c>ExecuteDelete</c> writes) ignored its <c>WHERE</c> and deleted every row — silently. The target reader
/// (<see cref="SharpCoreDB.Services.SqlDmlTarget"/>) now reads the alias and rewrites its qualifier to the bare column,
/// and refuses any statement it cannot read to the end instead of running the part it understood.
/// </summary>
public sealed class DeleteAliasTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dir;

    public DeleteAliasTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dir = Path.Combine(Path.GetTempPath(), $"SCDB_DeleteAlias_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, true);
            }
        }
        catch
        {
            // best effort
        }
    }

    private IDatabase NewDatabase(string mode)
    {
        var path = Path.Combine(_dir, mode == "single-file" ? $"alias_{Guid.NewGuid():N}.scdb" : $"alias_{Guid.NewGuid():N}");
        if (mode != "single-file")
        {
            Directory.CreateDirectory(path);
        }

        IDatabase db = _factory.Create(path, "pw", isReadOnly: false, config: new DatabaseConfig { NoEncryptMode = true });
        db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, name TEXT)");
        db.ExecuteSQL("INSERT INTO docs VALUES (1, 'a')");
        db.ExecuteSQL("INSERT INTO docs VALUES (2, 'b')");
        db.ExecuteSQL("INSERT INTO docs VALUES (3, 'c')");
        return db;
    }

    private static string[] Ids(IDatabase db) =>
        [.. db.ExecuteQuery("SELECT id FROM docs ORDER BY id").Select(r => Convert.ToString(r["id"])!)];

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public async Task DeleteFrom_AliasedTable_DeletesOnlyTheMatchingRows(string mode)
    {
        await using IDatabase db = NewDatabase(mode);

        db.ExecuteSQL("DELETE FROM docs AS a WHERE a.id = 1");

        Assert.Equal(1, db.GetLastChanges());
        Assert.Equal(["2", "3"], Ids(db));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public async Task DeleteFrom_BareAliasForm_DeletesOnlyTheMatchingRows(string mode)
    {
        await using IDatabase db = NewDatabase(mode);

        // SQLite accepts the alias without AS: `DELETE FROM t a WHERE a.id = 1`.
        db.ExecuteSQL("DELETE FROM docs a WHERE a.id = 2");

        Assert.Equal(1, db.GetLastChanges());
        Assert.Equal(["1", "3"], Ids(db));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public async Task DeleteFrom_QuotedTableAndAlias_DeletesOnlyTheMatchingRows(string mode)
    {
        await using IDatabase db = NewDatabase(mode);

        db.ExecuteSQL("DELETE FROM \"docs\" AS \"a\" WHERE \"a\".\"id\" = 3");

        Assert.Equal(1, db.GetLastChanges());
        Assert.Equal(["1", "2"], Ids(db));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public async Task DeleteFrom_AliasWithoutWhere_StillDeletesEveryRow(string mode)
    {
        await using IDatabase db = NewDatabase(mode);

        db.ExecuteSQL("DELETE FROM docs AS a");

        Assert.Equal(3, db.GetLastChanges());
        Assert.Empty(Ids(db));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public async Task DeleteFrom_AliasedWhereWithSubquery_DeletesOnlyTheMatchingRows(string mode)
    {
        // The subquery takes the AST route; the alias has to be gone before the statement reaches it.
        await using IDatabase db = NewDatabase(mode);

        db.ExecuteSQL("DELETE FROM docs AS a WHERE a.id IN (SELECT id FROM docs WHERE id = 2)");

        Assert.Equal(1, db.GetLastChanges());
        Assert.Equal(["1", "3"], Ids(db));
    }

    [Theory]
    [InlineData("DELETE FROM docs WHERE")]
    [InlineData("DELETE FROM docs AS a LIMIT 1")]
    [InlineData("DELETE FROM docs AS")]
    public async Task DeleteFrom_TextLeftOverAfterTheStatement_IsRefused_AndDeletesNothing(string sql)
    {
        // The old reader matched the table name and ignored the rest, so any statement it did not understand ran as
        // "delete every row". Leftover text is an error now, and the table is untouched.
        await using IDatabase db = NewDatabase("directory");

        var error = Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL(sql));

        Assert.Contains("Invalid DELETE syntax", error.Message, StringComparison.Ordinal);
        Assert.Equal(["1", "2", "3"], Ids(db));
    }

    [Fact]
    public async Task DeleteFrom_WithoutWhere_StillDeletesEveryRow()
    {
        // The pre-#908 capability the optional WHERE was added for (session 73) stays: an alias-free statement with no
        // WHERE is a deliberate "delete everything", not residue of a partial match.
        await using IDatabase db = NewDatabase("directory");

        db.ExecuteSQL("DELETE FROM docs");

        Assert.Equal(3, db.GetLastChanges());
        Assert.Empty(Ids(db));
    }
}
