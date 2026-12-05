// <copyright file="TableDdlGeneratorTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Schema;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Issue #574: SCDMS could not offer a table designer, an ER diagram or a schema compare because the client
/// metadata route exposed no foreign-key or CHECK constraint and there was no reliable round-trip — a generated
/// <c>CREATE TABLE</c> was "approximate" and could silently drop a constraint.
/// <para>
/// The fix publishes <see cref="IMetadataProvider.GetConstraints(string)"/> and
/// <see cref="IMetadataProvider.GetCreateTableScript(string)"/> over the engine's own model. These cases prove the
/// round-trip the report asks for: script a table, execute that script against a fresh database, and compare the
/// metadata of both tables — on directory *and* single-file storage.
/// </para>
/// </summary>
public sealed class TableDdlGeneratorTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_Ddl574_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    public TableDdlGeneratorTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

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
    [InlineData("directory")]
    [InlineData("single-file")]
    public void CreateTable_WithKeyUniqueCheckAndDefaults_RoundTripsThroughTheMetadataContract(string mode)
    {
        var source = Open(mode, "source");
        source.ExecuteSQL(
            "CREATE TABLE people (" +
            "id INTEGER PRIMARY KEY AUTOINCREMENT, " +
            "name TEXT NOT NULL DEFAULT 'anonymous', " +
            "email TEXT, " +
            "age INTEGER CHECK (age >= 0), " +
            "created DATETIME DEFAULT CURRENT_TIMESTAMP, " +
            "UNIQUE (name, email), " +
            "CHECK (age < 200))");

        var script = ScriptFor(source, "people");
        var roundTrip = ExecuteInFreshDatabase(mode, "people", script);

        Assert.Equal(DescribeColumns(source, "people"), DescribeColumns(roundTrip, "people"));
        Assert.Equal(DescribeConstraints(source, "people"), DescribeConstraints(roundTrip, "people"));
        Assert.Contains("PRIMARY KEY", script, StringComparison.Ordinal);
        Assert.Contains("CHECK (age < 200)", script, StringComparison.Ordinal);
        Assert.Contains("DEFAULT CURRENT_TIMESTAMP", script, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void CreateTable_ForAKeylessTable_DoesNotScriptTheInjectedRowId(string mode)
    {
        var source = Open(mode, "source-keyless");
        source.ExecuteSQL("CREATE TABLE notes (body TEXT)");

        var script = ScriptFor(source, "notes");
        var roundTrip = ExecuteInFreshDatabase(mode, "notes", script);

        Assert.DoesNotContain("_rowid", script, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            ((IMetadataProvider)source).GetTables().Single(t => t.Name == "notes").RowIdColumn,
            ((IMetadataProvider)roundTrip).GetTables().Single(t => t.Name == "notes").RowIdColumn);
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void CreateTable_WithAForeignKey_PreservesTheTargetAndTheReferentialActions(string mode)
    {
        var source = Open(mode, "source-fk");
        source.ExecuteSQL("CREATE TABLE customers (id INTEGER PRIMARY KEY)");
        source.ExecuteSQL(
            "CREATE TABLE orders (" +
            "id INTEGER PRIMARY KEY, " +
            "customer_id INTEGER, " +
            "FOREIGN KEY (customer_id) REFERENCES customers(id) ON DELETE CASCADE ON UPDATE SET NULL)");

        var script = ScriptFor(source, "orders");
        Assert.Contains("REFERENCES customers(id)", script, StringComparison.Ordinal);
        Assert.Contains("ON DELETE CASCADE", script, StringComparison.Ordinal);
        Assert.Contains("ON UPDATE SET NULL", script, StringComparison.Ordinal);

        // The referenced table has to exist for the foreign key to be readable, exactly as in the source database.
        var roundTrip = Open(mode, "roundtrip_fk");
        roundTrip.ExecuteSQL("CREATE TABLE customers (id INTEGER PRIMARY KEY)");
        roundTrip.ExecuteSQL(script);

        Assert.Equal(DescribeConstraints(source, "orders"), DescribeConstraints(roundTrip, "orders"));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void CreateTable_WithAQuotedIdentifier_KeepsTheNameAndTheCase(string mode)
    {
        // A quoted name keeps its case; a name that contains a space is not supported by either CREATE TABLE
        // reader yet (the single-file reader matches the table name with \w+ and the directory reader splits the
        // statement on whitespace), which is a documented limitation, not a round-trip failure.
        var source = Open(mode, "source-quoted");
        source.ExecuteSQL("CREATE TABLE \"OrderLines\" (\"LineId\" INTEGER PRIMARY KEY, \"TotalAmount\" REAL)");

        var script = ScriptFor(source, "OrderLines");
        var roundTrip = ExecuteInFreshDatabase(mode, "OrderLines", script);

        Assert.Equal(DescribeColumns(source, "OrderLines"), DescribeColumns(roundTrip, "OrderLines"));
        Assert.Equal(DescribeConstraints(source, "OrderLines"), DescribeConstraints(roundTrip, "OrderLines"));
    }

    [Fact]
    public void CreateTable_ForAnUnknownTable_ReturnsNull()
    {
        var db = Open("directory", "unknown");

        Assert.Null(((IMetadataProvider)db).GetCreateTableScript("does_not_exist"));
        Assert.Empty(((IMetadataProvider)db).GetConstraints("does_not_exist"));
    }

    [Fact]
    public void QuoteIdentifier_QuotesOnlyWhatTheReaderWouldMisread()
    {
        Assert.Equal("people", TableDdlGenerator.QuoteIdentifier("people"));
        Assert.Equal("\"order lines\"", TableDdlGenerator.QuoteIdentifier("order lines"));
        Assert.Equal("\"check\"", TableDdlGenerator.QuoteIdentifier("check"));
        Assert.Equal("\"9lives\"", TableDdlGenerator.QuoteIdentifier("9lives"));
    }

    [Theory]
    [InlineData("CASCADE", "CASCADE")]
    [InlineData("SETNULL", "SET NULL")]
    [InlineData("SET NULL", "SET NULL")]
    [InlineData("RESTRICT", "RESTRICT")]
    [InlineData("NO ACTION", null)]
    [InlineData("NOACTION", null)]
    [InlineData("", null)]
    public void ToSqlAction_MapsTheMetadataSpellingToTheSqlClause(string action, string? expected)
        => Assert.Equal(expected, TableDdlGenerator.ToSqlAction(action));

    [Theory]
    [InlineData(DataType.Integer, "INTEGER")]
    [InlineData(DataType.Long, "BIGINT")]
    [InlineData(DataType.Real, "REAL")]
    [InlineData(DataType.Blob, "BLOB")]
    [InlineData(DataType.Boolean, "BOOLEAN")]
    [InlineData(DataType.DateTime, "DATETIME")]
    [InlineData(DataType.Decimal, "DECIMAL")]
    [InlineData(DataType.Guid, "GUID")]
    [InlineData(DataType.Ulid, "ULID")]
    [InlineData(DataType.RowRef, "ROWREF")]
    [InlineData(DataType.Vector, "VECTOR")]
    [InlineData(DataType.String, "TEXT")]
    public void ToSqlTypeName_ForEveryEngineType_MapsToItsCanonicalName(DataType type, string expected)
        => Assert.Equal(expected, TableDdlGenerator.ToSqlTypeName(type));

    [Theory]
    [InlineData("Integer", "INTEGER")]
    [InlineData("string", "TEXT")]
    [InlineData("VARCHAR(10)", "VARCHAR(10)")]
    [InlineData(null, "TEXT")]
    public void ToSqlTypeName_ForAReportedTypeName_MapsItOrKeepsIt(string? typeName, string expected)
        => Assert.Equal(expected, TableDdlGenerator.ToSqlTypeName(typeName));

    private IDatabase Open(string mode, string name)
    {
        var safeName = name.Replace(' ', '_');
        var db = mode == "single-file"
            ? this._factory.CreateWithOptions(Path.Combine(this._root, $"{safeName}.scdb"), "pw", DatabaseOptions.CreateSingleFileDefault())
            : this._factory.Create(Path.Combine(this._root, safeName), "pw");

        this._opened.Add(db);
        return db;
    }

    private IDatabase ExecuteInFreshDatabase(string mode, string tableName, string script)
    {
        var db = Open(mode, $"roundtrip_{tableName}");
        db.ExecuteSQL(script);
        return db;
    }

    private static string ScriptFor(IDatabase db, string tableName)
    {
        var script = ((IMetadataProvider)db).GetCreateTableScript(tableName);
        Assert.NotNull(script);
        return script;
    }

    private static string[] DescribeColumns(IDatabase db, string tableName) =>
        [.. ((IMetadataProvider)db).GetColumns(tableName).Select(column =>
            $"{column.Name}|{column.DataType}|{column.Ordinal}|{column.IsNullable}|{column.IsPrimaryKey}|{column.IsUnique}|{column.IsAutoIncrement}|{column.DefaultValue}|{column.DefaultExpression}")];

    private static string[] DescribeConstraints(IDatabase db, string tableName) =>
        [.. ((IMetadataProvider)db).GetConstraints(tableName).Select(constraint =>
            $"{constraint.Kind}|{string.Join(",", constraint.Columns)}|{constraint.Expression}|{constraint.ReferencedTable}|{constraint.ReferencedColumn}|{constraint.OnUpdate}|{constraint.OnDelete}")];
}
