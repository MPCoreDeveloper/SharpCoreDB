// <copyright file="AutoValueSingleFileTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// A <c>ULID AUTO</c> / <c>GUID AUTO</c> column is generated on INSERT on both storage layouts, survives a
/// close/reopen, and an identity column keeps its declared position in <c>SELECT *</c>.
/// </summary>
public sealed class AutoValueSingleFileTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_Auto_Dir_{Guid.NewGuid():N}");
    private readonly string _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_Auto_{Guid.NewGuid():N}.scdb");

    public AutoValueSingleFileTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private IDatabase Open(bool singleFile)
    {
        if (singleFile)
        {
            return _factory.CreateWithOptions(_scdbPath, "pw", DatabaseOptions.CreateSingleFileDefault());
        }

        Directory.CreateDirectory(_dirPath);
        return _factory.Create(_dirPath, "pw");
    }

    [Theory]
    [InlineData(true, "ULID")]
    [InlineData(false, "ULID")]
    [InlineData(true, "GUID")]
    [InlineData(false, "GUID")]
    public void Insert_AutoUlidOrGuidColumnLastInDefinition_GeneratesValueAndSurvivesReopen(bool singleFile, string type)
    {
        string first, second;
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL($"CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT, token {type} AUTO)");
            db.ExecuteSQL("INSERT INTO t (id, name) VALUES (1, 'a')");
            db.ExecuteSQL("INSERT INTO t (id, name) VALUES (2, 'b')");
            var rows = db.ExecuteQuery("SELECT * FROM t ORDER BY id");
            first = Convert.ToString(rows[0]["token"])!;
            second = Convert.ToString(rows[1]["token"])!;
        }
        finally { (db as IDisposable)?.Dispose(); }

        Assert.False(string.IsNullOrEmpty(first));
        Assert.False(string.IsNullOrEmpty(second));
        Assert.NotEqual(first, second);

        var reopened = Open(singleFile);
        try
        {
            var rows = reopened.ExecuteQuery("SELECT * FROM t ORDER BY id");
            Assert.Equal(first, Convert.ToString(rows[0]["token"]));
            Assert.Equal(second, Convert.ToString(rows[1]["token"]));
        }
        finally { (reopened as IDisposable)?.Dispose(); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Select_IdentityColumnNotFirst_KeepsDeclaredPosition(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE t (name TEXT, seq INTEGER AUTO, note TEXT)");
            db.ExecuteSQL("INSERT INTO t (name, note) VALUES ('a', 'x')");
            var keys = db.ExecuteQuery("SELECT * FROM t")[0].Keys.ToList();
            Assert.Equal(["name", "seq", "note"], keys);
        }
        finally { (db as IDisposable)?.Dispose(); }
    }
}
