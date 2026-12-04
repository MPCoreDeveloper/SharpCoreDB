// <copyright file="ClientMetadataIdentityTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Issue #546, item 1: the client-facing metadata contract reported no row identity at all. <c>ColumnInfo</c>
/// carried Table/Name/DataType/Ordinal/IsNullable/Collation/IsHidden and the public
/// <c>FindByPrimaryKey</c> / <c>UpdateByPrimaryKey</c> / <c>DeleteByPrimaryKey</c> methods existed, but a client
/// could not discover which column to pass them, and <c>PRAGMA table_info(...)</c> — the SQLite discovery route —
/// threw <c>Unsupported SQL statement: PRAGMA TABLE_INFO('PEOPLE')</c> on directory storage.
/// <para>
/// The fix reports <see cref="DataStructures.ColumnInfo.IsPrimaryKey"/> / <c>IsUnique</c> / <c>IsAutoIncrement</c> /
/// <c>DefaultValue</c> / <c>DefaultExpression</c>, adds
/// <see cref="DataStructures.TableInfo.PrimaryKeyColumns"/> / <c>UniqueConstraints</c> / <c>RowIdColumn</c>, and answers
/// <c>PRAGMA table_info</c> through one implementation shared by both storage layouts.
/// </para>
/// </summary>
public sealed class ClientMetadataIdentityTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_Meta546_{Guid.NewGuid():N}");
    private readonly string _directoryPath;
    private readonly string _singleFilePath;

    public ClientMetadataIdentityTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
        _directoryPath = Path.Combine(_root, "db_dir");
        _singleFilePath = Path.Combine(_root, "db_file.scdb");
    }

    public void Dispose()
    {
        foreach (var db in _opened)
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
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of a temp directory.
        }
    }

    private readonly System.Collections.Generic.List<IDatabase> _opened = [];

    private IDatabase Open(string mode)
    {
        var db = mode == "single-file"
            ? _factory.CreateWithOptions(_singleFilePath, "pw", DatabaseOptions.CreateSingleFileDefault())
            : _factory.Create(_directoryPath, "pw");
        _opened.Add(db);
        return db;
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void GetColumns_ReportsKeyIdentityAndNullability(string mode)
    {
        var db = Open(mode);
        db.ExecuteSQL("CREATE TABLE people (id INTEGER PRIMARY KEY, name TEXT NOT NULL, email TEXT UNIQUE)");

        var columns = ((IMetadataProvider)db).GetColumns("people");

        Assert.True(columns.Single(c => c.Name == "id").IsPrimaryKey, "id must be reported as the primary key");
        Assert.False(columns.Single(c => c.Name == "name").IsPrimaryKey);
        Assert.True(columns.Single(c => c.Name == "email").IsUnique, "a declared UNIQUE column must be reported");
        Assert.False(columns.Single(c => c.Name == "id").IsUnique);
        Assert.False(columns.Single(c => c.Name == "name").IsNullable, "NOT NULL must be reported");
        Assert.True(columns.Single(c => c.Name == "email").IsNullable);
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void GetTables_ReportsPrimaryKeyColumnsAndUniqueConstraints(string mode)
    {
        var db = Open(mode);
        db.ExecuteSQL("CREATE TABLE people (id INTEGER PRIMARY KEY, name TEXT, email TEXT, UNIQUE (name, email))");

        var table = ((IMetadataProvider)db).GetTables().Single(t => t.Name == "people");

        Assert.Equal(new[] { "id" }, table.PrimaryKeyColumns);
        Assert.Contains(table.UniqueConstraints, constraint => constraint.SequenceEqual(new[] { "name", "email" }));
        Assert.Null(table.RowIdColumn);
    }

    [Theory]
    [InlineData("directory", "_rowid")]
    // Single-file storage does not inject a row id for a table without a declared key: there is no stable locator,
    // and saying so (null) is the contract a client can act on. Directory storage — the mode the reporter used —
    // identifies such a row by its ULID `_rowid`, which SQLite would call rowid.
    [InlineData("single-file", null)]
    public void GetTables_ReportsTheRowIdColumnForATableWithoutAPrimaryKey(string mode, string? expectedRowId)
    {
        var db = Open(mode);
        db.ExecuteSQL("CREATE TABLE notes (body TEXT)");

        var meta = (IMetadataProvider)db;
        var table = meta.GetTables().Single(t => t.Name == "notes");

        Assert.Equal(expectedRowId, table.RowIdColumn);
        Assert.DoesNotContain(meta.GetColumns("notes"), c => c.Name == "_rowid");
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void PragmaTableInfo_ReturnsSqliteRowShape(string mode)
    {
        var db = Open(mode);
        db.ExecuteSQL("CREATE TABLE people (id INTEGER PRIMARY KEY, name TEXT NOT NULL, email TEXT)");

        var rows = db.ExecuteQuery("PRAGMA table_info('people')", []);

        Assert.Equal(3, rows.Count);
        Assert.Equal(new[] { "cid", "name", "type", "notnull", "dflt_value", "pk" }, rows[0].Keys);
        Assert.Equal("id", rows[0]["name"]);
        Assert.Equal("INTEGER", rows[0]["type"]);
        Assert.Equal(1, Convert.ToInt32(rows[0]["pk"], CultureInfo.InvariantCulture));
        Assert.Equal(1, Convert.ToInt32(rows[0]["notnull"], CultureInfo.InvariantCulture));
        Assert.Equal("name", rows[1]["name"]);
        Assert.Equal(1, Convert.ToInt32(rows[1]["notnull"], CultureInfo.InvariantCulture));
        Assert.Equal(DBNull.Value, rows[1]["dflt_value"]);
        Assert.Equal(0, Convert.ToInt32(rows[2]["notnull"], CultureInfo.InvariantCulture));
        Assert.Equal(0, Convert.ToInt32(rows[2]["pk"], CultureInfo.InvariantCulture));

        // The quoted, double-quoted and unquoted forms name the same table, as in SQLite.
        Assert.Equal(3, db.ExecuteQuery("PRAGMA table_info(people)").Count);
        Assert.Equal(3, db.ExecuteQuery("PRAGMA table_info = \"people\"").Count);
        Assert.Empty(db.ExecuteQuery("PRAGMA table_info('missing')", []));
    }

    [Fact]
    public void PragmaTableInfo_AfterReopen_StillReportsTheKeyAndUniqueColumns()
    {
        var first = _factory.CreateWithOptions(_singleFilePath, "pw", DatabaseOptions.CreateSingleFileDefault());
        first.ExecuteSQL("CREATE TABLE people (id INTEGER PRIMARY KEY, email TEXT UNIQUE)");
        ((IDisposable)first).Dispose();

        var reopened = _factory.CreateWithOptions(_singleFilePath, "pw", DatabaseOptions.CreateSingleFileDefault());
        _opened.Add(reopened);
        var columns = ((IMetadataProvider)reopened).GetColumns("people");

        Assert.True(columns.Single(c => c.Name == "id").IsPrimaryKey);
        Assert.True(columns.Single(c => c.Name == "email").IsUnique);
        Assert.Equal(1, Convert.ToInt32(
            reopened.ExecuteQuery("PRAGMA table_info('people')", [])[0]["pk"], CultureInfo.InvariantCulture));
    }
}

