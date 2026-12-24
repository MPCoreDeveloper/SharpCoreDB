// <copyright file="UpdateAliasTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

namespace SharpCoreDB.Tests;

/// <summary>
/// Issue #911 item 2: EF Core's <c>ExecuteUpdate()</c> writes <c>UPDATE t AS a SET … WHERE a.id = 1</c>, which the
/// engine refused with <c>Invalid UPDATE syntax</c>. The target reader (<see cref="SharpCoreDB.Services.SqlDmlTarget"/>)
/// now reads the row alias and rewrites its qualifier to the bare column, exactly as it does for <c>DELETE</c>
/// (issue #908), and refuses a statement it cannot read to the end.
/// </summary>
public sealed class UpdateAliasTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dir;

    public UpdateAliasTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dir = Path.Combine(Path.GetTempPath(), $"SCDB_UpdateAlias_{Guid.NewGuid():N}");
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
        db.ExecuteSQL("CREATE TABLE Items (Id INTEGER PRIMARY KEY, V TEXT, N INTEGER)");
        db.ExecuteSQL("INSERT INTO Items (Id, V, N) VALUES (1, 'x', 10)");
        db.ExecuteSQL("INSERT INTO Items (Id, V, N) VALUES (2, 'x', 20)");
        return db;
    }

    private static string[] Rows(IDatabase db) =>
        [.. db.ExecuteQuery("SELECT Id, V, N FROM Items ORDER BY Id").Select(r => $"{r["Id"]}:{r["V"]}:{r["N"]}")];

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public async Task Update_AliasedTable_UpdatesOnlyTheMatchingRows(string mode)
    {
        await using IDatabase db = NewDatabase(mode);

        db.ExecuteSQL("UPDATE Items AS i SET V = 'y' WHERE i.Id = 1");

        Assert.Equal(1, db.GetLastChanges());
        Assert.Equal(["1:y:10", "2:x:20"], Rows(db));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public async Task Update_BareAliasForm_UpdatesOnlyTheMatchingRows(string mode)
    {
        await using IDatabase db = NewDatabase(mode);

        db.ExecuteSQL("UPDATE Items i SET V = 'z' WHERE i.Id = 2");

        Assert.Equal(1, db.GetLastChanges());
        Assert.Equal(["1:x:10", "2:z:20"], Rows(db));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public async Task Update_QuotedStatement_UpdatesOnlyTheMatchingRows(string mode)
    {
        // The exact shape EF Core's ExecuteUpdate writes, quotes and all.
        await using IDatabase db = NewDatabase(mode);

        db.ExecuteSQL("UPDATE \"Items\" AS \"i\" SET \"V\" = 'y' WHERE \"i\".\"Id\" = 2");

        Assert.Equal(1, db.GetLastChanges());
        Assert.Equal(["1:x:10", "2:y:20"], Rows(db));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public async Task Update_AliasedTable_SetExpressionReadingTheRow_UpdatesOnlyTheMatchingRows(string mode)
    {
        await using IDatabase db = NewDatabase(mode);

        db.ExecuteSQL("UPDATE Items AS i SET N = i.N + 1 WHERE i.Id = 1");

        Assert.Equal(1, db.GetLastChanges());
        Assert.Equal(["1:x:11", "2:x:20"], Rows(db));
    }

    [Theory]
    [InlineData("UPDATE Items AS i GARBAGE SET V = 'y'")]
    [InlineData("UPDATE Items AS i")]
    [InlineData("UPDATE Items SET")]
    public async Task Update_TextLeftOverAfterTheTarget_IsRefused_AndChangesNothing(string sql)
    {
        await using IDatabase db = NewDatabase("directory");

        var error = Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL(sql));

        Assert.Contains("Invalid UPDATE syntax", error.Message, StringComparison.Ordinal);
        Assert.Equal(["1:x:10", "2:x:20"], Rows(db));
    }

    [Fact]
    public async Task Update_WithoutWhere_StillChangesEveryRow()
    {
        await using IDatabase db = NewDatabase("directory");

        db.ExecuteSQL("UPDATE Items SET V = 'all'");

        Assert.Equal(2, db.GetLastChanges());
        Assert.Equal(["1:all:10", "2:all:20"], Rows(db));
    }
}
