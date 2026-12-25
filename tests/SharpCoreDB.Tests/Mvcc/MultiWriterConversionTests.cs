// <copyright file="MultiWriterConversionTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;

namespace SharpCoreDB.Tests.Mvcc;

/// <summary>
/// Follow-up on issue #926: an existing single-writer directory database can now be converted to
/// <see cref="ConcurrencyMode.MultiWriter"/> — <see cref="DatabaseFactory.ConvertToMultiWriter"/> copies schema and
/// rows through the logical copy into a fresh multi-writer database and swaps it in for the original. The converted
/// directory holds the MVCC store and no single-writer record files, opens as MultiWriter with every row, takes
/// writes, and is refused as SingleWriter; a refused or failed conversion leaves the original untouched.
/// </summary>
public sealed class MultiWriterConversionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb_convert_{Guid.NewGuid():N}");
    private readonly DatabaseFactory _factory;

    public MultiWriterConversionTests()
    {
        Directory.CreateDirectory(_root);
        _factory = new ServiceCollection().AddSharpCoreDB().BuildServiceProvider().GetRequiredService<DatabaseFactory>();
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }
        catch (IOException)
        {
            // cleanup best-effort
        }
    }

    private static Database Open(string path, ConcurrencyMode mode) =>
        new(
            new ServiceCollection().AddSharpCoreDB().BuildServiceProvider(),
            path,
            "convert-password",
            config: new DatabaseConfig { ConcurrencyMode = mode });

    private string SeedSingleWriter(string name)
    {
        var path = Path.Combine(_root, name);
        using var db = Open(path, ConcurrencyMode.SingleWriter);
        db.ExecuteSQL("CREATE TABLE acc (id INTEGER PRIMARY KEY, n INTEGER, note TEXT)");
        db.ExecuteSQL("INSERT INTO acc (id, n, note) VALUES (1, 100, 'a'), (2, 0, '')");
        db.ExecuteSQL("CREATE TABLE log (id INTEGER PRIMARY KEY, msg TEXT)");
        db.ExecuteSQL("INSERT INTO log (id, msg) VALUES (1, 'hello')");
        return path;
    }

    [Fact]
    public void ConvertToMultiWriter_CopiesSchemaAndRows_AndTheResultOpensAsMultiWriter()
    {
        var path = SeedSingleWriter("shop");

        var result = _factory.ConvertToMultiWriter(path, "convert-password");

        Assert.True(result.Success, result.Message);
        Assert.Equal(2, result.Tables);
        Assert.Equal(3, result.Rows);

        // The swap retired the single-writer record files and left a multi-writer directory.
        Assert.True(File.Exists(Path.Combine(path, Database.MvccLayoutMarkerFileName)));
        Assert.False(File.Exists(Path.Combine(path, "acc.dat")));

        using (var converted = Open(path, ConcurrencyMode.MultiWriter))
        {
            var rows = converted.ExecuteQuery("SELECT id, n, note FROM acc ORDER BY id");
            Assert.Equal(2, rows.Count);
            Assert.Equal(100L, Convert.ToInt64(rows[0]["n"]));
            Assert.Equal("a", Convert.ToString(rows[0]["note"]));
            Assert.Equal(0L, Convert.ToInt64(rows[1]["n"]));
            Assert.Equal(string.Empty, Convert.ToString(rows[1]["note"]));
            Assert.Equal("hello", Convert.ToString(Assert.Single(converted.ExecuteQuery("SELECT msg FROM log"))["msg"]));

            // It takes writes like any multi-writer database.
            converted.ExecuteSQL("INSERT INTO acc (id, n, note) VALUES (3, 7, 'new')");
        }

        using var reopened = Open(path, ConcurrencyMode.MultiWriter);
        Assert.Equal(3, reopened.ExecuteQuery("SELECT id FROM acc").Count);
    }

    [Fact]
    public void ConvertedDatabase_IsRefusedAsSingleWriter()
    {
        var path = SeedSingleWriter("refused");
        Assert.True(_factory.ConvertToMultiWriter(path, "convert-password").Success);

        var refused = Assert.Throws<InvalidOperationException>(() => Open(path, ConcurrencyMode.SingleWriter));
        Assert.Contains("MultiWriter", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ConvertToMultiWriter_OnAMultiWriterDatabase_IsRefused()
    {
        var path = Path.Combine(_root, "already");
        using (var db = Open(path, ConcurrencyMode.MultiWriter))
        {
            db.ExecuteSQL("CREATE TABLE acc (id INTEGER PRIMARY KEY, n INTEGER)");
            db.ExecuteSQL("INSERT INTO acc (id, n) VALUES (1, 100)");
        }

        var result = _factory.ConvertToMultiWriter(path, "convert-password");

        Assert.False(result.Success);
        Assert.Contains("already", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ConvertToMultiWriter_OnASingleFilePath_IsRefused()
    {
        var result = _factory.ConvertToMultiWriter(Path.Combine(_root, "bank.scdb"), "convert-password");

        Assert.False(result.Success);
        Assert.Contains("directory layout only", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ConvertToMultiWriter_WithTheWrongPassword_ChangesNothing()
    {
        var path = SeedSingleWriter("wrong-password");

        var result = _factory.ConvertToMultiWriter(path, "not-the-password");

        Assert.False(result.Success);
        Assert.False(File.Exists(Path.Combine(path, Database.MvccLayoutMarkerFileName)));

        // The original still opens as the single-writer database it was, with its rows.
        using var original = Open(path, ConcurrencyMode.SingleWriter);
        Assert.Equal(2, original.ExecuteQuery("SELECT id FROM acc").Count);
    }
}
