// <copyright file="EfCoreCommonCallTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore.Tests;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SharpCoreDB.EntityFrameworkCore;
using System.Data.Common;
using System.Globalization;

/// <summary>
/// Issue #911: three EF Core calls a fresh context makes failed on 2.3.17.
/// <list type="number">
/// <item><c>Any()</c>/<c>AnyAsync()</c> with a predicate threw <c>InvalidOperationException: Cannot read the Value
/// property of a Nullable object that has no value</c>: the provider's command read the select item of
/// <c>SELECT EXISTS (SELECT 1 FROM "Items" AS "i" WHERE "i"."Id" = 1)</c> as a column name, found no such column, and
/// handed the shaper a reader with no columns.</item>
/// <item><c>ExecuteUpdate()</c> threw <c>Invalid UPDATE syntax</c> on <c>UPDATE Items AS i SET …</c> — the aliased
/// target of issue #908.</item>
/// <item><c>BeginTransactionAsync()</c> on a new context threw <c>Connection not initialized</c> because the
/// connection was checked before it was opened; it worked after <c>OpenConnectionAsync()</c>.</item>
/// </list>
/// </summary>
public sealed class EfCoreCommonCallTests : IDisposable
{
    private const string ItemsDdl = "CREATE TABLE Items (Id INTEGER PRIMARY KEY, V TEXT)";

    private readonly string _root;

    public EfCoreCommonCallTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"scdb-ef911-{Guid.NewGuid():N}");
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

    private string Seed(string mode)
    {
        var path = Path.Combine(_root, mode == "single-file" ? $"items_{Guid.NewGuid():N}.scdb" : $"items_{Guid.NewGuid():N}");
        if (mode != "single-file")
        {
            Directory.CreateDirectory(path);
        }

        using var setup = CreateContext(path);
        using var create = OpenCommand(setup, ItemsDdl);
        create.ExecuteNonQuery();
        using var first = OpenCommand(setup, "INSERT INTO Items (Id, V) VALUES (1, 'x')");
        first.ExecuteNonQuery();
        using var second = OpenCommand(setup, "INSERT INTO Items (Id, V) VALUES (2, 'x')");
        second.ExecuteNonQuery();
        return path;
    }

    private static CommonCallContext CreateContext(string path) => new(
        new DbContextOptionsBuilder<CommonCallContext>()
            .UseSharpCoreDB($"Data Source={path};Password=CommonCalls123;Cache=Shared")
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);

    private static DbCommand OpenCommand(DbContext context, string sql)
    {
        context.Database.OpenConnection();
        var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        return command;
    }

    private static string ReadValue(DbContext context, string sql)
    {
        using var command = OpenCommand(context, sql);
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        return Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture) ?? "<null>";
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public async Task Any_WithAPredicate_AnswersTrueForAMatchAndFalseForNone(string mode)
    {
        var path = Seed(mode);

        using var context = CreateContext(path);

        Assert.True(context.Items.Any(e => e.Id == 1));
        Assert.False(context.Items.Any(e => e.Id == 99));
        Assert.True(await context.Items.AnyAsync(e => e.Id == 1));
        Assert.False(await context.Items.AnyAsync(e => e.Id == 99));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public async Task ExecuteUpdate_OnAnAliasedStatement_UpdatesOnlyTheMatchedRow(string mode)
    {
        var path = Seed(mode);

        using (var context = CreateContext(path))
        {
            // EF gives the table an alias: `UPDATE Items AS i SET V = @p WHERE i.Id = 1`.
            var affected = context.Items.Where(e => e.Id == 1).ExecuteUpdate(s => s.SetProperty(e => e.V, "y"));
            Assert.Equal(1, affected);

            await context.Items.Where(e => e.Id == 2).ExecuteUpdateAsync(s => s.SetProperty(e => e.V, "z"));
        }

        using var reader = CreateContext(path);
        Assert.Equal("y", ReadValue(reader, "SELECT V FROM Items WHERE Id = 1"));
        Assert.Equal("z", ReadValue(reader, "SELECT V FROM Items WHERE Id = 2"));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public async Task BeginTransactionAsync_OnAFreshContext_BeginsWithoutOpenConnection(string mode)
    {
        var path = Seed(mode);

        using var context = CreateContext(path);

        // No OpenConnectionAsync() first: EF Core opens the connection itself, as it does for every relational provider.
        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            await context.Database.ExecuteSqlRawAsync("INSERT INTO Items (Id, V) VALUES (3, 'z')");
            await transaction.CommitAsync();
        }

        Assert.True(context.Items.Any(e => e.Id == 3));

        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            await context.Database.ExecuteSqlRawAsync("DELETE FROM Items WHERE Id = 3");
            await transaction.RollbackAsync();
        }

        Assert.True(context.Items.Any(e => e.Id == 3));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public async Task BeginTransaction_OnAFreshContext_BeginsWithoutOpenConnection(string mode)
    {
        var path = Seed(mode);

        using var context = CreateContext(path);
        using var transaction = context.Database.BeginTransaction();
        transaction.Rollback();
    }
}

public sealed class CommonItem
{
    public int Id { get; set; }

    public string? V { get; set; }
}

internal sealed class CommonCallContext(DbContextOptions<CommonCallContext> options) : DbContext(options)
{
    public DbSet<CommonItem> Items => Set<CommonItem>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<CommonItem>(builder =>
        {
            builder.ToTable("Items");
            builder.HasKey(i => i.Id);
            builder.Property(i => i.Id).ValueGeneratedNever();
        });
    }
}
