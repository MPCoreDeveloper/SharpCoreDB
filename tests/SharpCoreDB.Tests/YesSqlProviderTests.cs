// <copyright file="YesSqlProviderTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System.Data;
using SharpCoreDB.Provider.YesSql;
using YesSql;
using YesSql.Indexes;
using YesSql.Provider.Sqlite;
using YesSql.Serialization;
using YesSql.Sql;

/// <summary>
/// Regression coverage for the SharpCoreDB YesSql document store (issue #1220).
/// </summary>
public sealed class YesSqlProviderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_YesSql_{Guid.NewGuid():N}");

    public YesSqlProviderTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public async Task UseSharpCoreDB_InitializeAndSaveQuery_RoundTripsDocument()
    {
        var config = CreateConfiguration(Path.Combine(_root, "orc.scdb"));
        var store = StoreFactory.Create(config);

        await store.InitializeAsync();

        using (var session = store.CreateSession(false))
        {
            await session.SaveAsync(new Doc { Title = "Doc1" }, false, null, CancellationToken.None);
            await session.SaveChangesAsync();
        }

        using var querySession = store.CreateSession(false);
        var loaded = await querySession.Query<Doc>().FirstOrDefaultAsync();

        Assert.NotNull(loaded);
        Assert.Equal("Doc1", loaded.Title);
    }

    [Fact]
    public async Task UseSharpCoreDB_IndexProvider_RoundTripsDocument()
    {
        var config = CreateConfiguration(Path.Combine(_root, "index.scdb"));
        var store = StoreFactory.Create(config);
        await store.InitializeAsync();
        await CreateDocByTitleIndexTableAsync(config);
        store.RegisterIndexes<DocByTitleIndexProvider>();

        using (var session = store.CreateSession(false))
        {
            await session.SaveAsync(new Doc { Title = "Indexed" }, false, null, CancellationToken.None);
            await session.SaveChangesAsync();
        }

        using var querySession = store.CreateSession(false);
        var loaded = await querySession
            .Query<Doc, DocByTitle>(index => index.Title == "Indexed")
            .FirstOrDefaultAsync();
        var indexRows = await querySession.QueryIndex<DocByTitle>().ListAsync();

        Assert.NotNull(loaded);
        Assert.Equal("Indexed", loaded.Title);
        Assert.Single(indexRows);
        Assert.Equal("Indexed", indexRows[0].Title);
    }

    [Fact]
    public async Task UseSharpCoreDB_Reopen_PersistsDocuments()
    {
        var databasePath = Path.Combine(_root, "reopen.scdb");
        var store = StoreFactory.Create(CreateConfiguration(databasePath));
        await store.InitializeAsync();

        long documentId;
        using (var session = store.CreateSession(false))
        {
            var document = new Doc { Title = "Persisted" };
            await session.SaveAsync(document, false, null, CancellationToken.None);
            await session.SaveChangesAsync();
            documentId = document.Id;
        }

        var reopenedStore = StoreFactory.Create(CreateConfiguration(databasePath));
        await reopenedStore.InitializeAsync();

        using var reopenedSession = reopenedStore.CreateSession(false);
        var loaded = await reopenedSession.GetAsync<Doc>(documentId);

        Assert.NotNull(loaded);
        Assert.Equal("Persisted", loaded.Title);
    }

    [Fact]
    public async Task UseSharpCoreDB_ConcurrentSessions_RoundTripsDocuments()
    {
        var store = StoreFactory.Create(CreateConfiguration(Path.Combine(_root, "concurrent.scdb")));
        await store.InitializeAsync();

        await Task.WhenAll(
            SaveDocumentAsync(store, "ConcurrentA"),
            SaveDocumentAsync(store, "ConcurrentB"));

        using var querySession = store.CreateSession(false);
        var documents = await querySession.Query<Doc>().ListAsync();

        Assert.Equal(2, documents.Count);
        Assert.Contains(documents, document => document.Title == "ConcurrentA");
        Assert.Contains(documents, document => document.Title == "ConcurrentB");
    }

    [Fact]
    public async Task UseSharpCoreDB_ManualSqliteDialect_RoundTripsDocument()
    {
        var config = CreateConfiguration(Path.Combine(_root, "manual-dialect.scdb"));
        config.SqlDialect = new SqliteDialect();
        var store = StoreFactory.Create(config);

        await store.InitializeAsync();

        using (var session = store.CreateSession(false))
        {
            await session.SaveAsync(new Doc { Title = "ManualDialect" }, false, null, CancellationToken.None);
            await session.SaveChangesAsync();
        }

        using var querySession = store.CreateSession(false);
        var loaded = await querySession.Query<Doc>().FirstOrDefaultAsync();

        Assert.NotNull(loaded);
        Assert.Equal("ManualDialect", loaded.Title);
    }

    private static async Task SaveDocumentAsync(IStore store, string title)
    {
        using var session = store.CreateSession(false);
        await session.SaveAsync(new Doc { Title = title }, false, null, CancellationToken.None);
        await session.SaveChangesAsync();
    }

    private static async Task CreateDocByTitleIndexTableAsync(Configuration config)
    {
        await using var connection = config.ConnectionFactory.CreateConnection();
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(config.IsolationLevel);
        var builder = new SchemaBuilder(config, transaction);
        await builder.CreateMapIndexTableAsync<DocByTitle>(column => column
            .Column<string>(nameof(DocByTitle.Title)));
        await transaction.CommitAsync();
    }

    private static Configuration CreateConfiguration(string databasePath)
    {
        var config = new Configuration();
        config.UseSharpCoreDB($"Data Source={databasePath};Password=P@ssw0rd!X", "orc_", IsolationLevel.ReadUncommitted);
        config.UseDefaultIdGenerator();
        config.ContentSerializer = new DefaultContentSerializer();
        return config;
    }

    public sealed class Doc
    {
        public long Id { get; set; }

        public string? Title { get; set; }

        public long Version { get; set; }
    }

    public sealed class DocByTitle : MapIndex
    {
        public string Title { get; set; } = "";
    }

    public sealed class DocByTitleIndexProvider : IndexProvider<Doc>
    {
        public override void Describe(DescribeContext<Doc> context)
        {
            context
                .For<DocByTitle>()
                .Map(document => new DocByTitle { Title = document.Title ?? "" });
        }
    }
}
