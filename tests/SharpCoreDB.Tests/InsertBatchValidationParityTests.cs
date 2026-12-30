// <copyright file="InsertBatchValidationParityTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// T015 (#1128) parity canaries for the per-batch INSERT validation plan: defaults, type coercion,
/// NOT NULL error text/row index, type-mismatch error text, duplicate PKs, computed generated columns
/// (fallback path) and explicit generated-key observation must match the previous validation contract.
/// </summary>
public sealed class InsertBatchValidationParityTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dir;

    public InsertBatchValidationParityTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dir = Path.Combine(Path.GetTempPath(), $"SCDB_BatchValidation_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch { }
    }

    private Database Open() => (Database)_factory.Create(_dir, "pw", isReadOnly: false, config: new DatabaseConfig
    {
        NoEncryptMode = true,
    });

    [Fact]
    public void InsertBatch_DefaultsCoercionAndSerialization_StayExact()
    {
        using var db = Open();
        db.ExecuteSQL("CREATE TABLE val_t (id INTEGER PRIMARY KEY, name TEXT NOT NULL, age INTEGER DEFAULT 7, score REAL)");

        db.InsertBatch("val_t", new List<Dictionary<string, object>>
        {
            new() { ["id"] = 1, ["name"] = "a", ["score"] = 1.5 },
            new() { ["id"] = 2, ["name"] = "b", ["age"] = "12", ["score"] = 2.5 },
        });

        var rows = db.ExecuteQuery("SELECT * FROM val_t ORDER BY id");
        Assert.Equal(2, rows.Count);
        Assert.Equal(7, Convert.ToInt32(rows[0]["age"], CultureInfo.InvariantCulture));
        Assert.Equal(12, Convert.ToInt32(rows[1]["age"], CultureInfo.InvariantCulture));
        Assert.Equal("b", Convert.ToString(rows[1]["name"], CultureInfo.InvariantCulture));
    }

    [Fact]
    public void InsertBatch_NotNullViolation_ThrowsExactMessageWithRowIndex()
    {
        using var db = Open();
        db.ExecuteSQL("CREATE TABLE nn_t (id INTEGER PRIMARY KEY, name TEXT NOT NULL)");

        var ex = Assert.Throws<InvalidOperationException>(() =>
            db.InsertBatch("nn_t", new List<Dictionary<string, object>>
            {
                new() { ["id"] = 1, ["name"] = "ok" },
                new() { ["id"] = 2, ["name"] = DBNull.Value },
            }));

        Assert.Equal("Column 'name' cannot be NULL in row 1", ex.Message);
        Assert.Empty(db.ExecuteQuery("SELECT * FROM nn_t"));
    }

    [Fact]
    public void InsertBatch_TypeMismatch_ThrowsExactMessage()
    {
        using var db = Open();
        db.ExecuteSQL("CREATE TABLE tm_t (id INTEGER PRIMARY KEY, age INTEGER)");

        var ex = Assert.Throws<InvalidOperationException>(() =>
            db.InsertBatch("tm_t", new List<Dictionary<string, object>>
            {
                new() { ["id"] = 1, ["age"] = "not-a-number" },
            }));

        Assert.Equal("Type mismatch for column age in row 0: expected Integer, got String", ex.Message);
    }

    [Fact]
    public void InsertBatch_DuplicatePrimaryKey_ThrowsExactMessage()
    {
        using var db = Open();
        db.ExecuteSQL("CREATE TABLE pk_t (id INTEGER PRIMARY KEY, name TEXT)");

        var ex = Assert.Throws<InvalidOperationException>(() =>
            db.InsertBatch("pk_t", new List<Dictionary<string, object>>
            {
                new() { ["id"] = 1, ["name"] = "a" },
                new() { ["id"] = 1, ["name"] = "b" },
            }));

        Assert.Equal("Batch contains duplicate primary key value: '1'", ex.Message);
    }

    [Fact]
    public void InsertBatch_ComputedGeneratedColumn_FallsBackAndComputesValues()
    {
        using var db = Open();
        db.ExecuteSQL("CREATE TABLE comp_t (id INTEGER PRIMARY KEY, qty INTEGER, price DECIMAL, " +
                      "total DECIMAL GENERATED ALWAYS AS (qty * price) STORED)");

        db.InsertBatch("comp_t", new List<Dictionary<string, object>>
        {
            new() { ["id"] = 1, ["qty"] = 3, ["price"] = 2.5m },
            new() { ["id"] = 2, ["qty"] = 4, ["price"] = 1.25m },
        });

        var rows = db.ExecuteQuery("SELECT id, total FROM comp_t ORDER BY id");
        Assert.Equal(7.5m, Convert.ToDecimal(rows[0]["total"], CultureInfo.InvariantCulture));
        Assert.Equal(5.0m, Convert.ToDecimal(rows[1]["total"], CultureInfo.InvariantCulture));
    }

    [Fact]
    public void InsertBatch_ExplicitGeneratedKeys_AdvanceIdentityForNextInsert()
    {
        using var db = Open();
        db.ExecuteSQL("CREATE TABLE seq_t (id INTEGER PRIMARY KEY, name TEXT)");

        db.InsertBatch("seq_t", new List<Dictionary<string, object>>
        {
            new() { ["id"] = 100, ["name"] = "a" },
            new() { ["id"] = 200, ["name"] = "b" },
        });
        db.InsertBatch("seq_t", new List<Dictionary<string, object>>
        {
            new() { ["name"] = "auto" },
        });

        var autoId = db.ExecuteQuery("SELECT id FROM seq_t WHERE name = 'auto'");
        Assert.Single(autoId);
        Assert.True(Convert.ToInt64(autoId[0]["id"], CultureInfo.InvariantCulture) > 200);
    }
}
