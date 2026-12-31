// <copyright file="Issue1221FluentMigratorTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Tests;

using FluentMigrator;
using FluentMigrator.Runner;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SharpCoreDB.Extensions.Extensions;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Regression tests for issue #1221: AddSharpCoreDBFluentMigrator must register the default sqlite generator so
/// MigrateUp runs without an explicit AddSQLite() call.
/// </summary>
public sealed class Issue1221FluentMigratorTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"issue1221_{Guid.NewGuid():N}.scdb");

    [Fact]
    public async Task MigrateUp_WithDefaultRegistration_CreatesTableWithSqliteGenerator()
    {
        var bootstrapServices = new ServiceCollection();
        bootstrapServices.AddSharpCoreDB();
        using var bootstrapProvider = bootstrapServices.BuildServiceProvider();
        var factory = bootstrapProvider.GetRequiredService<DatabaseFactory>();
        await using var database = factory.CreateWithOptions(_dbPath, "test-password", DatabaseOptions.CreateSingleFileDefault());
        try
        {
            var services = new ServiceCollection();
            services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Warning));
            services.AddSingleton<IDatabase>(database);
            services.AddSharpCoreDBFluentMigrator(runner => runner
                .ScanIn(typeof(Issue1221_CreateWidgets).Assembly)
                .For.Migrations());

            using var provider = services.BuildServiceProvider();
            var runner = provider.GetRequiredService<IMigrationRunner>();

            runner.MigrateUp(Issue1221_CreateWidgets.MigrationVersion);

            database.ExecuteSQL("INSERT INTO Widgets (Id, Name) VALUES (1, 'gear')");
            var rows = database.ExecuteQuery("SELECT Name FROM Widgets WHERE Id = 1");
            Assert.Single(rows);
            Assert.Equal("gear", rows[0]["Name"]?.ToString());
        }
        finally
        {
            TempDatabaseFiles.DeleteAll([_dbPath]);
        }
    }

    public void Dispose() => TempDatabaseFiles.DeleteAll([_dbPath]);
}

[Migration(Issue1221_CreateWidgets.MigrationVersion)]
public sealed class Issue1221_CreateWidgets : Migration
{
    public const long MigrationVersion = 122100;

    public override void Up() => Create.Table("Widgets")
        .WithColumn("Id").AsInt32().PrimaryKey()
        .WithColumn("Name").AsString().NotNullable();

    public override void Down() => Delete.Table("Widgets");
}
