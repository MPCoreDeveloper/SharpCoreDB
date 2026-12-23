// <copyright file="SequenceMetadataTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// Issue #874, section 1: sequences were persisted with the catalogue but no client could enumerate them — no
/// <see cref="IMetadataProvider"/> member, no <c>information_schema.sequences</c> view — and a bare
/// <c>SELECT NEXT VALUE FOR seq</c> (no alias) failed with "unsupported expression". Every case runs on both storage
/// layouts, and the reopen cases prove the metadata reads the persisted state.
/// </summary>
public sealed class SequenceMetadataTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _basePath;

    public SequenceMetadataTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _basePath = Path.Combine(Path.GetTempPath(), $"SCDB_SequenceMetadata_{Guid.NewGuid():N}");
    }

    public void Dispose()
    {
        foreach (var path in new[] { _basePath, _basePath + "_copy" })
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { /* best-effort cleanup */ }
            try { if (File.Exists(path + ".scdb")) File.Delete(path + ".scdb"); } catch { /* best-effort cleanup */ }
        }
    }

    private IDatabase Open(bool singleFile, string? path = null)
    {
        path ??= _basePath;
        return singleFile
            ? _factory.CreateWithOptions(path + ".scdb", "pw", DatabaseOptions.CreateSingleFileDefault())
            : _factory.Create(path, "pw");
    }

    private static IMetadataProvider Metadata(IDatabase db) => Assert.IsAssignableFrom<IMetadataProvider>(db);

    private static string Text(object? value) =>
        value is null or DBNull ? "NULL" : Convert.ToString(value, CultureInfo.InvariantCulture)!;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GetSequences_AfterCreateAndNextValue_ReportsDefinitionAndCurrentValue(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE SEQUENCE order_seq START WITH 10 INCREMENT BY 5");
            db.ExecuteSQL("CREATE SEQUENCE fresh_seq");
            db.ExecuteQuery("SELECT NEXT VALUE FOR order_seq AS n");
            db.ExecuteQuery("SELECT NEXT VALUE FOR order_seq AS n");

            var sequences = Metadata(db).GetSequences();

            Assert.Equal(["fresh_seq", "order_seq"], sequences.Select(static s => s.Name));
            var fresh = sequences[0];
            Assert.Equal("public", fresh.Schema);
            Assert.Equal("fresh_seq", fresh.LocalName);
            Assert.Equal(1, fresh.StartWith);
            Assert.Equal(1, fresh.IncrementBy);
            Assert.Null(fresh.CurrentValue);

            var order = sequences[1];
            Assert.Equal("public", order.Schema);
            Assert.Equal(10, order.StartWith);
            Assert.Equal(5, order.IncrementBy);
            Assert.Equal(15, order.CurrentValue);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GetSequences_AfterReopen_ReportsThePersistedCurrentValue(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE SEQUENCE order_seq START WITH 10 INCREMENT BY 5");
            db.ExecuteQuery("SELECT NEXT VALUE FOR order_seq AS n");
            db.ExecuteQuery("SELECT NEXT VALUE FOR order_seq AS n");
            db.ExecuteQuery("SELECT NEXT VALUE FOR order_seq AS n");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        var reopened = Open(singleFile);
        try
        {
            var sequence = Assert.Single(Metadata(reopened).GetSequences());
            Assert.Equal("order_seq", sequence.Name);
            Assert.Equal(10, sequence.StartWith);
            Assert.Equal(5, sequence.IncrementBy);
            Assert.Equal(20, sequence.CurrentValue);

            var row = Assert.Single(reopened.ExecuteQuery(
                "SELECT sequence_name, current_value FROM information_schema.sequences"));
            Assert.Equal("order_seq|20", Text(row["sequence_name"]) + "|" + Text(row["current_value"]));
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GetSequences_AfterDrop_NoLongerReportsTheSequence(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            Assert.Empty(Metadata(db).GetSequences());

            db.ExecuteSQL("CREATE SEQUENCE s1");
            db.ExecuteSQL("CREATE SEQUENCE s2");
            db.ExecuteSQL("DROP SEQUENCE s1");

            Assert.Equal("s2", Assert.Single(Metadata(db).GetSequences()).Name);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InformationSchemaSequences_ReportsEveryColumnAndFilters(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            Assert.Empty(db.ExecuteQuery("SELECT sequence_name FROM information_schema.sequences"));

            db.ExecuteSQL("CREATE SEQUENCE order_seq START WITH 10 INCREMENT BY 5");
            db.ExecuteSQL("CREATE SEQUENCE down_seq START WITH -1 INCREMENT BY -1");
            db.ExecuteQuery("SELECT NEXT VALUE FOR order_seq AS n");

            var all = db.ExecuteQuery("SELECT * FROM information_schema.sequences ORDER BY sequence_name");
            Assert.Equal(2, all.Count);
            Assert.Equal(
                [
                    "sequence_catalog", "sequence_schema", "sequence_name", "data_type",
                    "numeric_precision", "numeric_precision_radix", "numeric_scale",
                    "start_value", "minimum_value", "maximum_value", "increment", "cycle_option",
                    "current_value",
                ],
                all[0].Keys);

            var order = all[1];
            Assert.Equal("public", Text(order["sequence_schema"]));
            Assert.Equal("order_seq", Text(order["sequence_name"]));
            Assert.Equal("bigint", Text(order["data_type"]));
            Assert.Equal("10", Text(order["start_value"]));
            Assert.Equal("5", Text(order["increment"]));
            Assert.Equal(long.MinValue.ToString(CultureInfo.InvariantCulture), Text(order["minimum_value"]));
            Assert.Equal(long.MaxValue.ToString(CultureInfo.InvariantCulture), Text(order["maximum_value"]));
            Assert.Equal("NO", Text(order["cycle_option"]));
            Assert.Equal("10", Text(order["current_value"]));
            Assert.Equal("NULL", Text(all[0]["current_value"]));

            var filtered = Assert.Single(db.ExecuteQuery(
                "SELECT sequence_name AS name, increment FROM information_schema.sequences WHERE sequence_name = 'down_seq'"));
            Assert.Equal("down_seq|-1", Text(filtered["name"]) + "|" + Text(filtered["increment"]));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SchemaQualifiedSequence_ResolvesEverySpellingAndReportsItsSchema(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE SCHEMA sales");
            db.ExecuteSQL("CREATE SEQUENCE sales.seq START WITH 100");

            Assert.Equal("100", Text(Assert.Single(db.ExecuteQuery("SELECT NEXT VALUE FOR sales.seq AS n"))["n"]));
            Assert.Equal("101", Text(Assert.Single(db.ExecuteQuery("SELECT NEXT VALUE FOR \"sales\".\"seq\" AS n"))["n"]));
            Assert.Equal("102", Text(Assert.Single(db.ExecuteQuery("SELECT nextval('sales.seq') AS n"))["n"]));

            var sequence = Assert.Single(Metadata(db).GetSequences());
            Assert.Equal("sales.seq", sequence.Name);
            Assert.Equal("sales", sequence.Schema);
            Assert.Equal("seq", sequence.LocalName);
            Assert.Equal(102, sequence.CurrentValue);

            var row = Assert.Single(db.ExecuteQuery(
                "SELECT sequence_schema, sequence_name FROM information_schema.sequences WHERE sequence_schema = 'sales'"));
            Assert.Equal("sales|seq", Text(row["sequence_schema"]) + "|" + Text(row["sequence_name"]));

            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("CREATE SEQUENCE \"sales\".\"seq\""));
            db.ExecuteSQL("DROP SEQUENCE \"sales\".seq");
            Assert.Empty(Metadata(db).GetSequences());
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SelectNextValueFor_WithoutAlias_IsNamedByItsExpressionText(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE SEQUENCE order_seq START WITH 10 INCREMENT BY 5");

            var bare = Assert.Single(db.ExecuteQuery("SELECT NEXT VALUE FOR order_seq"));
            Assert.Equal("NEXT VALUE FOR order_seq", Assert.Single(bare.Keys));
            Assert.Equal("10", Text(bare["NEXT VALUE FOR order_seq"]));

            var withOther = Assert.Single(db.ExecuteQuery("SELECT NEXT VALUE FOR order_seq, 1 AS one"));
            Assert.Equal("15", Text(withOther["NEXT VALUE FOR order_seq"]));
            Assert.Equal("1", Text(withOther["one"]));

            var implicitAlias = Assert.Single(db.ExecuteQuery("SELECT NEXT VALUE FOR order_seq n"));
            Assert.Equal("20", Text(implicitAlias["n"]));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GetCreateScript_RecreatesTheDeclaredDefinition(bool singleFile)
    {
        List<string> scripts;
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE SEQUENCE order_seq START WITH 10 INCREMENT BY 5");
            db.ExecuteSQL("CREATE SCHEMA sales");
            db.ExecuteSQL("CREATE SEQUENCE sales.\"Odd Seq\" START WITH -3 INCREMENT BY -2");
            scripts = [.. Metadata(db).GetSequences().Select(static s => s.GetCreateScript())];
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        Assert.Equal(
            [
                "CREATE SEQUENCE order_seq START WITH 10 INCREMENT BY 5",
                "CREATE SEQUENCE sales.\"Odd Seq\" START WITH -3 INCREMENT BY -2",
            ],
            scripts);

        var copy = Open(singleFile, _basePath + "_copy");
        try
        {
            foreach (var script in scripts)
            {
                copy.ExecuteSQL(script);
            }

            var recreated = Metadata(copy).GetSequences();
            Assert.Equal(["order_seq", "sales.Odd Seq"], recreated.Select(static s => s.Name));
            Assert.Equal([10L, -3L], recreated.Select(static s => s.StartWith));
            Assert.Equal([5L, -2L], recreated.Select(static s => s.IncrementBy));
        }
        finally
        {
            (copy as IDisposable)?.Dispose();
        }
    }
}
