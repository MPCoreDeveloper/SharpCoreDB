// <copyright file="EfCore11MigrationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore.Tests.Migrations;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging;
using SharpCoreDB.EntityFrameworkCore;

/// <summary>
/// Issue #1079 (spec 014 T028/T029): an EF Core 11-shaped migration (file-scoped namespace, class named after the
/// migration ID) applied by <c>Database.Migrate()</c>, the model snapshot's <c>LastMigrationId</c> and the old-snapshot
/// warning, plus the tooling rows that have a provider-side pin (<c>--context "*"</c> as several contexts in one
/// assembly, <c>--offline</c> as reading the migration list without a database).
/// </summary>
public sealed class EfCore11MigrationTests : IDisposable
{
    private readonly string _root;

    public EfCore11MigrationTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"scdb-ef11mig-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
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
        catch
        {
            // cleanup best-effort
        }
    }

    private string NewPath(string name) => Path.Combine(_root, $"{name}_{Guid.NewGuid():N}");

    /// <summary>
    /// T028: <c>Migrate()</c> applies the EF 11-shaped migration and writes the history row. Before issue #1079 this
    /// path did not exist at all: the provider registered no <c>IHistoryRepository</c> and no
    /// <c>IRelationalDatabaseCreator</c>, so <c>Migrate()</c> threw while the migrator was being activated.
    /// </summary>
    [Fact]
    public void EfCore11ShapedMigration_IsAppliedByMigrate_AndRecordedInTheHistoryTable()
    {
        using var context = new EfCore11ShapedContext(
            new DbContextOptionsBuilder<EfCore11ShapedContext>()
                .UseSharpCoreDB($"Data Source={NewPath("shaped")};Password=Migrate123;Cache=Shared")
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .Options);

        var assembly = context.GetService<IMigrationsAssembly>();
        Assert.Equal(["20261118152232_AddBlog"], assembly.Migrations.Keys);
        Assert.Equal("_20261118152232_AddBlog", assembly.Migrations["20261118152232_AddBlog"].Name);

        context.Database.Migrate();

        context.Blogs.Add(new EfCore11Blog { Id = 1, Name = "first" });
        context.SaveChanges();
        Assert.Equal("first", context.Blogs.Single().Name);

        var connection =
            (SharpCoreDB.EntityFrameworkCore.Storage.SharpCoreDBConnection)context.Database.GetDbConnection();
        connection.Open();
        var row = ((System.Collections.IEnumerable)connection.DbInstance!.ExecuteQuery(
                "SELECT * FROM \"__EFMigrationsHistory\""))
            .Cast<System.Collections.Generic.IDictionary<string, object>>()
            .Single();
        Assert.Equal("20261118152232_AddBlog", row["MigrationId"]);
        Assert.Equal("11.0.1", row["ProductVersion"]);
    }

    /// <summary>
    /// Breaking change 7 of 7 (EF Core 11): the warning for snapshots created by older EF versions. EF Core's migrator
    /// compares the snapshot's <c>ProductVersion</c> with its own major version and logs
    /// <see cref="RelationalEventId.OldMigrationVersionWarning"/> instead of throwing the pending-model-changes error:
    /// the provider has to let that through and apply the migration, which this pin holds together with the snapshot's
    /// <see cref="ModelSnapshot.LastMigrationId"/> (EF 11 records the latest migration id in the snapshot).
    /// </summary>
    [Fact]
    public void OldSnapshot_MigrateLogsOldMigrationVersionWarning_AndReadsTheSnapshotsLastMigrationId()
    {
        var messages = new List<string>();
        using var context = new EfCore11StaleSnapshotContext(
            new DbContextOptionsBuilder<EfCore11StaleSnapshotContext>()
                .UseSharpCoreDB($"Data Source={NewPath("stale")};Password=Migrate123;Cache=Shared")
                .LogTo(messages.Add, LogLevel.Warning)
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .Options);

        var assembly = context.GetService<IMigrationsAssembly>();
        Assert.NotNull(assembly.ModelSnapshot);
        Assert.Equal("20261118152233_AddWidget", assembly.ModelSnapshot!.LastMigrationId);

        context.Database.Migrate();

        Assert.Contains(messages, m => m.Contains("OldMigrationVersionWarning", StringComparison.Ordinal));
        Assert.Contains(
            messages,
            m => m.Contains("was created with EF Core version '9.0.0'", StringComparison.Ordinal));
        Assert.Equal(0, context.Widgets.Count());
    }

    /// <summary>
    /// T029, the <c>--context "*"</c> row: several contexts in one assembly, each with its own migration assembly
    /// (EF filters the types by their <c>[DbContext]</c> attribute), so every context is migrated on its own — and the
    /// migration list is read without opening the database (the <c>--offline</c> row: the metadata the offline
    /// <c>migrations remove</c>/<c>database drop</c> commands need).
    /// </summary>
    [Fact]
    public void TwoContextsInOneAssembly_EachResolvesItsOwnMigrations_WithoutOpeningTheDatabase()
    {
        using var first = new EfCore11ShapedContext(
            new DbContextOptionsBuilder<EfCore11ShapedContext>()
                .UseSharpCoreDB($"Data Source={NewPath("wildcard-a")};Password=Migrate123;Cache=Shared")
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .Options);
        using var second = new EfCore11StaleSnapshotContext(
            new DbContextOptionsBuilder<EfCore11StaleSnapshotContext>()
                .UseSharpCoreDB($"Data Source={NewPath("wildcard-b")};Password=Migrate123;Cache=Shared")
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .Options);

        Assert.Equal(["20261118152232_AddBlog"], first.GetService<IMigrationsAssembly>().Migrations.Keys);
        Assert.Equal(["20261118152233_AddWidget"], second.GetService<IMigrationsAssembly>().Migrations.Keys);
        // Offline: the migration list and the snapshot are model metadata, so reading them creates no database file.
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }
}

internal sealed class EfCore11Blog
{
    public int Id { get; set; }

    public string? Name { get; set; }
}

internal sealed class EfCore11Widget
{
    public int Id { get; set; }
}

/// <summary>The context of the EF 11-shaped migration (no snapshot, so only the migration is applied).</summary>
internal sealed class EfCore11ShapedContext(DbContextOptions<EfCore11ShapedContext> options) : DbContext(options)
{
    public DbSet<EfCore11Blog> Blogs => Set<EfCore11Blog>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
        => modelBuilder.Entity<EfCore11Blog>(b =>
        {
            b.ToTable("EF11Blogs");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
        });
}

/// <summary>The context whose snapshot claims an older EF major version.</summary>
internal sealed class EfCore11StaleSnapshotContext(DbContextOptions<EfCore11StaleSnapshotContext> options)
    : DbContext(options)
{
    public DbSet<EfCore11Widget> Widgets => Set<EfCore11Widget>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
        => modelBuilder.Entity<EfCore11Widget>(b =>
        {
            b.ToTable("EF11Widgets");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
        });
}
