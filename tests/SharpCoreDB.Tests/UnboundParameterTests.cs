// <copyright file="UnboundParameterTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Data.Provider;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// A positional <c>?</c> placeholder without a value is an error, as Microsoft.Data.Sqlite reports it, on both storages
/// and through the ADO.NET provider. It used to run as text: <c>SELECT * FROM t WHERE a = ?</c> answered no rows, and a
/// statement given fewer values than placeholders had the rest filled with NULL. A <c>?</c> inside a string literal or
/// a comment is not a placeholder.
/// </summary>
public sealed class UnboundParameterTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public UnboundParameterTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_UnboundParameterTests_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_UnboundParameterTests_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteQuery_UnboundPlaceholder_Throws(bool singleFile)
    {
        var db = OpenWithRow(singleFile);
        try
        {
            var error = Assert.Throws<ArgumentException>(() => db.ExecuteQuery("SELECT a FROM t WHERE a = ?"));
            Assert.Contains("Missing required parameter", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteQuery_FewerValuesThanPlaceholders_Throws(bool singleFile)
    {
        var db = OpenWithRow(singleFile);
        try
        {
            var parameters = new Dictionary<string, object?> { ["0"] = 1L };

            Assert.Throws<ArgumentException>(() => db.ExecuteQuery("SELECT a FROM t WHERE a = ? OR a = ?", parameters));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteSql_UnboundPlaceholder_ThrowsAndWritesNothing(bool singleFile)
    {
        var db = OpenWithRow(singleFile);
        try
        {
            Assert.Throws<ArgumentException>(() => db.ExecuteSQL("INSERT INTO t VALUES (?)"));
            Assert.Throws<ArgumentException>(() => db.ExecuteSQL("DELETE FROM t WHERE a = ?"));

            Assert.Equal([1L], db.ExecuteQuery("SELECT a FROM t").Select(static r => Convert.ToInt64(r["a"])));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteQuery_BoundPlaceholder_StillAnswers(bool singleFile)
    {
        var db = OpenWithRow(singleFile);
        try
        {
            var rows = db.ExecuteQuery("SELECT a FROM t WHERE a = ?", new Dictionary<string, object?> { ["0"] = 1L });

            Assert.Equal([1L], rows.Select(static r => Convert.ToInt64(r["a"])));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData("SELECT a FROM t WHERE a <> 'why?'", false)]
    [InlineData("SELECT a FROM t WHERE a <> 'why?'", true)]
    [InlineData("SELECT a FROM t WHERE a <> 'it''s ?'", false)]
    [InlineData("SELECT a FROM t WHERE a <> 'it''s ?'", true)]
    public void ExecuteQuery_QuestionMarkInLiteral_IsNoPlaceholder(string sql, bool singleFile)
    {
        var db = OpenWithRow(singleFile);
        try
        {
            Assert.Equal([1L], db.ExecuteQuery(sql).Select(static r => Convert.ToInt64(r["a"])));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void AdoCommand_UnboundPlaceholder_Throws()
    {
        using var connection = new SharpCoreDBConnection($"Path={_dirPath};Password=pw");
        connection.Open();
        using (var create = connection.CreateCommand())
        {
            create.CommandText = "CREATE TABLE t (a INTEGER)";
            create.ExecuteNonQuery();
        }

        using var query = connection.CreateCommand();
        query.CommandText = "SELECT a FROM t WHERE a = ?";

        var error = Assert.ThrowsAny<Exception>(() => query.ExecuteReader());
        Assert.IsType<ArgumentException>(error.GetBaseException());
    }

    [Theory]
    [InlineData("SELECT ? -- ?", new[] { 7 })]
    [InlineData("SELECT ? /* ? */, ?", new[] { 7, 18 })]
    [InlineData("SELECT '?', ?", new[] { 12 })]
    public void ExtractPositionalParameterPositions_SkipsLiteralsAndComments(string sql, int[] expected)
    {
        Assert.Equal(expected, ParameterBinder.ExtractPositionalParameterPositions(sql));
    }

    private IDatabase OpenWithRow(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        db.ExecuteSQL("CREATE TABLE t (a INTEGER)");
        db.ExecuteSQL("INSERT INTO t VALUES (1)");
        return db;
    }
}
