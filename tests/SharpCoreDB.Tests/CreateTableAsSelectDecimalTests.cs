// <copyright file="CreateTableAsSelectDecimalTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// <c>CREATE TABLE copy AS SELECT</c> over a DECIMAL column failed on directory storage with
/// <c>Type mismatch for column price: expected Real, got Decimal</c>: the copy declared the column REAL from its values,
/// and a REAL column refused a decimal value. The copy now declares DECIMAL, as PostgreSQL keeps the type, and a REAL
/// column takes a decimal value as a double. Single-file storage also read every DECIMAL back as a double after a
/// reopen. Both layouts, with a reopen.
/// </summary>
public sealed class CreateTableAsSelectDecimalTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_CtasDecimal_{Guid.NewGuid():N}");

    public CreateTableAsSelectDecimalTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _provider = services.BuildServiceProvider();
        _factory = _provider.GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public static TheoryData<bool> Layouts => new() { false, true };

    public void Dispose()
    {
        _provider.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A file still held by the OS is left to the temp folder's own cleanup.
        }
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void Ctas_OverADecimalColumn_CopiesTheExactValue_AndDeclaresDecimal(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE p (id INTEGER PRIMARY KEY, price DECIMAL(10,2), qty INTEGER, r REAL)");
            db.ExecuteSQL("INSERT INTO p VALUES (1, 9.99, 3, 1.5)");
            db.ExecuteSQL("INSERT INTO p VALUES (2, 0.10, 4, 2.25)");

            db.ExecuteSQL("CREATE TABLE copy AS SELECT * FROM p");
            db.ExecuteSQL("CREATE TABLE prices AS SELECT id, price FROM p WHERE qty > 3");

            AssertCopied(db);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        var reopened = Open(singleFile);
        try
        {
            AssertCopied(reopened);
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void RealColumn_TakesADecimalParameter(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE m (id INTEGER PRIMARY KEY, r REAL)");
            db.ExecuteSQL("INSERT INTO m (id, r) VALUES (@id, @r)", new Dictionary<string, object?> { ["@id"] = 1, ["@r"] = 2.5m });
            db.ExecuteSQL("INSERT INTO m (id, r) SELECT 2, price FROM (SELECT CAST(3.25 AS DECIMAL) AS price)");

            var rows = db.ExecuteQuery("SELECT id, r FROM m ORDER BY id");
            Assert.Equal([2.5, 3.25], rows.Select(static r => Convert.ToDouble(r["r"], CultureInfo.InvariantCulture)));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static void AssertCopied(IDatabase db)
    {
        // The source too: single-file storage read a DECIMAL back as a double after a reopen (9.990000000000000213).
        var source = db.ExecuteQuery("SELECT price FROM p ORDER BY id");
        Assert.All(source, static r => Assert.IsType<decimal>(r["price"]));
        Assert.Equal([9.99m, 0.10m], source.Select(static r => (decimal)r["price"]));

        var rows = db.ExecuteQuery("SELECT id, price, qty, r FROM copy ORDER BY id");
        Assert.Equal([9.99m, 0.10m], rows.Select(static r => Convert.ToDecimal(r["price"], CultureInfo.InvariantCulture)));
        Assert.Equal([3, 4], rows.Select(static r => Convert.ToInt32(r["qty"], CultureInfo.InvariantCulture)));
        Assert.Equal([1.5, 2.25], rows.Select(static r => Convert.ToDouble(r["r"], CultureInfo.InvariantCulture)));

        var price = ((IMetadataProvider)db).GetColumns("copy").Single(static c => c.Name == "price");
        Assert.Equal(nameof(DataType.Decimal), price.DataType, ignoreCase: true);

        var single = Assert.Single(db.ExecuteQuery("SELECT id, price FROM prices"));
        Assert.Equal(0.10m, Convert.ToDecimal(single["price"], CultureInfo.InvariantCulture));
    }

    private IDatabase Open(bool singleFile) => singleFile
        ? _factory.CreateWithOptions(Path.Combine(_root, "ctas.scdb"), "pw", DatabaseOptions.CreateSingleFileDefault())
        : _factory.Create(Path.Combine(_root, "ctas"), "pw");
}
