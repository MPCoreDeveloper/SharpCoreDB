// <copyright file="NpgsqlTypeLoadingTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Text;
using SharpCoreDB.Server.Core;
using static SharpCoreDB.Server.IntegrationTests.BinaryProtocolTestClient;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Npgsql opens a connection by loading the server's types with one simple query of four statements
/// (<c>Assets/NpgsqlTypeLoading.sql</c>, captured from Npgsql 11.0.0) and reads each result by column position.
/// Each statement is answered in the columns it selects: the base types with their namespace, and no composite
/// fields or enum labels, as the engine has neither.
/// </summary>
public sealed class NpgsqlTypeLoadingTests : IAsyncLifetime
{
    private readonly TestServerFixture _fixture = new();

    public async ValueTask InitializeAsync() => await _fixture.InitializeAsync();

    public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();

    [Fact]
    public void TryHandleCatalogQuery_NpgsqlTypesStatement_ShouldAnswerInItsColumns()
    {
        var (rows, columns) = Answer(Statements()[1]);

        Assert.Equal(["nspname", "oid", "typname", "typtype", "typnotnull", "elemtypoid"], columns);
        var int4 = Assert.Single(rows, static r => Equals(r["typname"], "int4"));
        Assert.Equal("pg_catalog", int4["nspname"]);
        Assert.Equal("23", int4["oid"]);
        Assert.Equal("b", int4["typtype"]);
        Assert.Equal("f", int4["typnotnull"]);
        Assert.Null(int4["elemtypoid"]);
        // Every type is a base type but unknown, the pseudo-type Npgsql sends a parameter in for the server to type, and the
        // arrays the catalog's columns are typed with (_int2, _oid, _text), which Npgsql's statement reports as 'a' with
        // their element type, after every base type.
        Assert.All(rows, static r => Assert.Equal(TypTypeOf((string)r["typname"]!), r["typtype"]));
        Assert.Equal("21", Assert.Single(rows, static r => Equals(r["typname"], "_int2"))["elemtypoid"]);
        Assert.True(rows.FindIndex(static r => Equals(r["typtype"], "a")) > rows.FindLastIndex(static r => !Equals(r["typtype"], "a")));
        Assert.Equal("705", Assert.Single(rows, static r => Equals(r["typname"], "unknown"))["oid"]);
    }

    private static string TypTypeOf(string name) => name switch
    {
        "unknown" => "p",
        _ when name.StartsWith('_') => "a",
        _ => "b",
    };

    [Theory]
    [InlineData(23)]   // int4
    [InlineData(20)]   // int8
    [InlineData(701)]  // float8
    [InlineData(25)]   // text
    [InlineData(17)]   // bytea
    [InlineData(16)]   // bool
    [InlineData(1114)] // timestamp
    [InlineData(2950)] // uuid
    [InlineData(19)]   // name, and below the other types a catalog column is described with
    [InlineData(18)]   // "char"
    [InlineData(21)]   // int2
    [InlineData(26)]   // oid
    [InlineData(700)]  // float4
    [InlineData(1043)] // varchar
    [InlineData(22)]   // int2vector
    [InlineData(30)]   // oidvector
    [InlineData(1005)] // _int2
    [InlineData(1028)] // _oid
    [InlineData(1009)] // _text
    public void TryHandleCatalogQuery_NpgsqlTypesStatement_ShouldListEveryTypeARowDescriptionNames(int oid)
    {
        var (rows, _) = Answer(Statements()[1]);

        Assert.Contains(rows, r => Equals(r["oid"], oid.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void TryHandleCatalogQuery_NpgsqlCompositeFieldsStatement_ShouldAnswerNoRowsInItsColumns()
    {
        var (rows, columns) = Answer(Statements()[2]);

        Assert.Equal(["oid", "attname", "atttypid"], columns);
        Assert.Empty(rows);
    }

    [Fact]
    public void TryHandleCatalogQuery_NpgsqlEnumLabelsStatement_ShouldAnswerNoRowsInItsColumns()
    {
        var (rows, columns) = Answer(Statements()[3]);

        Assert.Equal(["oid", "enumlabel"], columns);
        Assert.Empty(rows);
    }

    [Fact]
    public async Task HandleQueryAsync_NpgsqlTypeLoadingQuery_ShouldAnswerFourResultsInTheirColumns()
    {
        var sql = await File.ReadAllTextAsync(AssetPath, TestContext.Current.CancellationToken);
        var messages = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            return await QueryAsync(stream, sql, cancellationToken);
        });

        var descriptions = messages.Where(static m => m.Type == (byte)'T').Select(RowDescriptionNames).ToList();
        Assert.Equal(4, descriptions.Count);
        Assert.Equal(["version"], descriptions[0]);
        Assert.Equal(["nspname", "oid", "typname", "typtype", "typnotnull", "elemtypoid"], descriptions[1]);
        Assert.Equal(["oid", "attname", "atttypid"], descriptions[2]);
        Assert.Equal(["oid", "enumlabel"], descriptions[3]);
        Assert.Equal(4, messages.Count(static m => m.Type == (byte)'C'));
        Assert.DoesNotContain(messages, static m => m.Type == (byte)'E');
        Assert.Equal((byte)'Z', messages[^1].Type);
    }

    /// <summary>
    /// Npgsql 6, 7 and 8 load enum labels with <c>SELECT pg_type.oid, enumlabel …</c> rather than 9's
    /// <c>SELECT typ.oid, enumlabel …</c>; the statement was answered by the catalog named longest in it, in columns
    /// those versions do not read. Npgsql 9.0.5 and 10.0.4 send the same text as 11.0.0 (the asset above).
    /// </summary>
    [Theory]
    [InlineData("NpgsqlTypeLoading-7.sql")]
    [InlineData("NpgsqlTypeLoading-8.sql")]
    public async Task HandleQueryAsync_OlderNpgsqlTypeLoadingQuery_ShouldAnswerFourResultsInTheirColumns(string asset)
    {
        var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Assets", asset), TestContext.Current.CancellationToken);
        var messages = await ConverseAsync(_fixture, async (stream, cancellationToken) =>
        {
            await StartAsync(stream, cancellationToken);
            return await QueryAsync(stream, sql, cancellationToken);
        });

        var descriptions = messages.Where(static m => m.Type == (byte)'T').Select(RowDescriptionNames).ToList();
        Assert.Equal(4, descriptions.Count);
        Assert.Equal(["version"], descriptions[0]);
        Assert.Equal(["nspname", "oid", "typname", "typtype", "typnotnull", "elemtypoid"], descriptions[1]);
        Assert.Equal(["oid", "attname", "atttypid"], descriptions[2]);
        Assert.Equal(["oid", "enumlabel"], descriptions[3]);
        Assert.DoesNotContain(messages, static m => m.Type == (byte)'E');
    }

    private static string AssetPath => Path.Combine(AppContext.BaseDirectory, "Assets", "NpgsqlTypeLoading.sql");

    private static List<string> Statements()
    {
        var statements = SqlStatementSplitter.Split(File.ReadAllText(AssetPath, Encoding.UTF8));
        Assert.Equal(4, statements.Count);
        return statements;
    }

    private (List<Dictionary<string, object?>> Rows, List<string> Columns) Answer(string statement)
    {
        var service = _fixture.GetPgCatalogService();
        var database = _fixture.DatabaseRegistry!.GetDatabase("testdb")!.Database;
        Assert.True(service.TryHandleCatalogQuery(statement, database, "testdb", "admin", out var rows, out var columns));
        return (rows, columns);
    }
}
