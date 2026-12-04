// <copyright file="InformationSchemaConstraintTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Issue #546: <c>information_schema.table_constraints</c> and its siblings were recognised and answered
/// <b>empty</b> with their standard column list, so a client — including the binary and WebSocket protocols, which run
/// SQL — could not discover a primary key, a unique constraint or a foreign key at all. They now read the engine's
/// model through <see cref="SharpCoreDB.DataStructures.TableConstraints"/>, the same reader behind the gRPC
/// <c>GetSchema</c> RPC and the REST <c>/schema</c> endpoint.
/// </summary>
public sealed class InformationSchemaConstraintTests : IDisposable
{
    private readonly IDatabase _db;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_InfoSchema546_{Guid.NewGuid():N}");

    public InformationSchemaConstraintTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        var factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _db = factory.Create(_root, "pw");

        _db.ExecuteSQL("CREATE TABLE customers (id INTEGER PRIMARY KEY, name TEXT)");
        _db.ExecuteSQL(
            "CREATE TABLE orders (id INTEGER PRIMARY KEY, code TEXT UNIQUE, amount INTEGER CHECK (amount > 0), customer_id INTEGER REFERENCES customers(id))");
        _db.ExecuteSQL("CREATE TABLE notes (body TEXT)");
    }

    public void Dispose()
    {
        try
        {
            (_db as IDisposable)?.Dispose();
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

    private List<Dictionary<string, object>> Query(string sql) => _db.ExecuteQuery(sql);

    [Fact]
    public void SelectTableConstraints_ReportsThePrimaryKeyUniqueAndCheck()
    {
        var rows = Query(
            "SELECT constraint_name, constraint_type, table_name FROM information_schema.table_constraints WHERE table_name = 'orders'");

        Assert.Contains(rows, r => (string)r["constraint_type"] == "PRIMARY KEY");
        Assert.Contains(rows, r => (string)r["constraint_name"] == "PRIMARY_KEY:orders");

        var unique = Assert.Single(rows, r => (string)r["constraint_type"] == "UNIQUE");
        Assert.Equal("UNIQUE:orders:code", unique["constraint_name"]);

        Assert.Contains(rows, r => (string)r["constraint_type"] == "CHECK");
        Assert.Contains(rows, r => (string)r["constraint_type"] == "FOREIGN KEY");
        Assert.All(rows, r => Assert.Equal("orders", r["table_name"]));
    }

    [Fact]
    public void SelectTableConstraints_DoesNotReportNotNullAsAConstraint()
    {
        // The standard reports NOT NULL through columns.is_nullable, not as a table constraint.
        var rows = Query(
            "SELECT constraint_type FROM information_schema.table_constraints WHERE table_name = 'orders'");

        Assert.DoesNotContain(rows, r => (string)r["constraint_type"] == "NOT NULL");
    }

    [Fact]
    public void SelectKeyColumnUsage_ReportsTheColumnAndItsPosition()
    {
        var rows = Query(
            "SELECT constraint_name, column_name, ordinal_position FROM information_schema.key_column_usage WHERE table_name = 'orders' ORDER BY constraint_name");

        var primaryKey = Assert.Single(rows, r => (string)r["constraint_name"] == "PRIMARY_KEY:orders");
        Assert.Equal("id", primaryKey["column_name"]);
        Assert.Equal(1, Convert.ToInt32(primaryKey["ordinal_position"]));

        var unique = Assert.Single(rows, r => (string)r["constraint_name"] == "UNIQUE:orders:code");
        Assert.Equal("code", unique["column_name"]);
    }

    [Fact]
    public void SelectReferentialConstraints_NamesTheReferencedKey()
    {
        var row = Assert.Single(Query(
            "SELECT constraint_name, unique_constraint_name, update_rule, delete_rule FROM information_schema.referential_constraints"));

        Assert.Equal("FOREIGN_KEY:orders:customer_id:customers", row["constraint_name"]);
        Assert.Equal("PRIMARY_KEY:customers", row["unique_constraint_name"]);
        Assert.NotNull(row["update_rule"]);
        Assert.NotNull(row["delete_rule"]);
    }

    [Fact]
    public void SelectConstraintColumnUsage_ResolvesAConstraintToItsColumn()
    {
        var rows = Query(
            "SELECT table_name, column_name, constraint_name FROM information_schema.constraint_column_usage WHERE constraint_name = 'UNIQUE:orders:code'");

        var row = Assert.Single(rows);
        Assert.Equal("orders", row["table_name"]);
        Assert.Equal("code", row["column_name"]);
    }

    [Fact]
    public void SelectCheckConstraints_ReportsTheExpression()
    {
        var row = Assert.Single(Query(
            "SELECT constraint_name, check_clause FROM information_schema.check_constraints WHERE constraint_name = 'CHECK:orders:amount'"));

        Assert.Contains("amount", (string)row["check_clause"], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SelectTableConstraints_ForATableWithoutConstraints_ReturnsNoRows()
    {
        var rows = Query(
            "SELECT constraint_name FROM information_schema.table_constraints WHERE table_name = 'notes'");

        Assert.Empty(rows);
    }
}
