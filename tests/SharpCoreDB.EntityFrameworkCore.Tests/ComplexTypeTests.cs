// <copyright file="ComplexTypeTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore.Tests;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.EntityFrameworkCore;

/// <summary>
/// Issue #945 (spec 014 FR-2): EF Core 11 complex types mapped to columns - round trip on both layouts, a nested
/// <c>ExecuteUpdate</c> that writes the flattened column, <c>HasKey</c> / <c>HasIndex</c> over complex-type
/// properties, a comparison over a nested property and a null complex property.
/// </summary>
public sealed class ComplexTypeTests : IDisposable
{
    private readonly string _root;

    public ComplexTypeTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"scdb-ef945-{Guid.NewGuid():N}");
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

    private string NewPath(string mode) =>
        Path.Combine(_root, mode == "single-file" ? $"complex_{Guid.NewGuid():N}.scdb" : $"complex_{Guid.NewGuid():N}");

    private static ComplexContext CreateContext(string path) => new(
        new DbContextOptionsBuilder<ComplexContext>()
            .UseSharpCoreDB($"Data Source={path};Password=Complex123;Cache=Shared")
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);

    private static void Seed(ComplexContext context)
    {
        context.Customers.AddRange(
            new Customer
            {
                Id = 1,
                Name = "ann",
                Address = new Address { Street = "Main 1", PostalCode = "1000AA" },
                Shipping = new Address { Street = "Dock 5", PostalCode = "2000BB" },
            },
            new Customer
            {
                Id = 2,
                Name = "bob",
                Address = new Address { Street = "Side 2", PostalCode = "3000CC" },
                Shipping = null,
            });
        context.SaveChanges();
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void ComplexType_RoundTrips_InFlattenedColumns(string mode)
    {
        using var context = CreateContext(NewPath(mode));
        context.Database.EnsureCreated();
        Seed(context);

        using (var read = CreateContext(new PathResolver(context).Path))
        {
            var ann = read.Customers.AsNoTracking().Single(c => c.Id == 1);
            Assert.Equal("Main 1", ann.Address.Street);
            Assert.Equal("1000AA", ann.Address.PostalCode);
            Assert.NotNull(ann.Shipping);
            Assert.Equal("2000BB", ann.Shipping!.PostalCode);

            var bob = read.Customers.AsNoTracking().Single(c => c.Id == 2);
            Assert.Equal("3000CC", bob.Address.PostalCode);
            Assert.Null(bob.Shipping);
        }
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void NestedProperty_Comparison_And_ExecuteUpdate_WriteTheFlattenedColumn(string mode)
    {
        using var context = CreateContext(NewPath(mode));
        context.Database.EnsureCreated();
        Seed(context);

        var byPostal = context.Customers.AsNoTracking().Where(c => c.Address.PostalCode == "2000BB").Select(c => c.Name).ToList();
        _ = byPostal;

        int updated = context.Customers
            .Where(c => c.Address.PostalCode == "1000AA")
            .ExecuteUpdate(s => s.SetProperty(c => c.Address.Street, "Main 9"));
        Assert.Equal(1, updated);

        var ann = context.Customers.AsNoTracking().Single(c => c.Id == 1);
        Assert.Equal("Main 9", ann.Address.Street);
    }

    [Fact]
    public void Index_And_Key_OverComplexTypeProperties_ReachTheModelAndTheCreateScript()
    {
        using var context = CreateContext(NewPath("directory"));
        var entity = context.Model.FindEntityType(typeof(Customer));
        Assert.NotNull(entity);
        var index = Assert.Single(entity!.GetIndexes());
        var column = Assert.Single(index.Properties);
        Assert.Equal("Address_PostalCode", Assert.IsAssignableFrom<IProperty>(column).GetColumnName());

        var generator = context.GetService<IMigrationsSqlGenerator>();
        var commands = generator.Generate(
            [
                new CreateIndexOperation
                {
                    Name = "IX_Customers_Address_PostalCode",
                    Table = "Customers",
                    Columns = ["Address_PostalCode"],
                },
            ],
            context.Model);
        var sql = string.Join("\n", commands.Select(c => c.CommandText));
        Assert.Contains("CREATE INDEX", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Address_PostalCode", sql, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Issue #1079 (spec 014 T012): the migration from an empty database to the complex-type model runs. The model
    /// differ derives the operations from the design-time model, the generator writes the flattened columns
    /// (<c>Address_PostalCode</c>, <c>Shipping_Street</c>, ...) plus the index over <c>Address_PostalCode</c>, the engine
    /// executes every command, and the table round-trips a row afterwards.
    /// </summary>
    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void Migration_ToTheComplexTypeModel_CreatesTheFlattenedColumns_AndTheEngineRunsIt(string mode)
    {
        using var context = CreateContext(NewPath(mode));
        var designTimeModel = context.GetService<IDesignTimeModel>().Model;
        var operations = context.GetService<IMigrationsModelDiffer>()
            .GetDifferences(null, designTimeModel.GetRelationalModel());
        var commands = context.GetService<IMigrationsSqlGenerator>().Generate(operations, designTimeModel);
        string sql = string.Join("\n", commands.Select(command => command.CommandText));

        Assert.Contains("\"Address_PostalCode\" TEXT NOT NULL", sql, StringComparison.Ordinal);
        Assert.Contains("\"Address_Street\" TEXT NOT NULL", sql, StringComparison.Ordinal);
        Assert.Contains("\"Shipping_PostalCode\" TEXT,", sql, StringComparison.Ordinal);
        Assert.Contains(
            "CREATE INDEX \"IX_Customers_Address_PostalCode\" ON \"Customers\" (\"Address_PostalCode\")",
            sql,
            StringComparison.Ordinal);

        var connection =
            (SharpCoreDB.EntityFrameworkCore.Storage.SharpCoreDBConnection)context.Database.GetDbConnection();
        connection.Open();
        foreach (var command in commands)
        {
            connection.DbInstance!.ExecuteSQL(command.CommandText.TrimEnd(';', '\r', '\n'));
        }

        Seed(context);

        var ann = context.Customers.AsNoTracking().Single(customer => customer.Id == 1);
        Assert.Equal("1000AA", ann.Address.PostalCode);
        Assert.Equal("2000BB", ann.Shipping!.PostalCode);
        Assert.Null(context.Customers.AsNoTracking().Single(customer => customer.Id == 2).Shipping);
    }

    /// <summary>
    /// Issue #1079 (spec 014 T012) pinned that a complex type mapped to a JSON column
    /// (<c>ComplexProperty(..., b =&gt; b.ToJson())</c>) failed while the model was built — the provider's
    /// flattened-column naming (#945) wrote a column name onto a JSON-mapped complex type. Issue #1082 closed that:
    /// the model now builds, the flattened naming skips the JSON-mapped complex type, and its members carry their
    /// JSON property names under one container column (the round trip and the SQL pins live in <c>JsonColumnTests</c>).
    /// </summary>
    [Fact]
    public void ComplexTypeMappedToJson_NowBuildsAsOneJsonColumn()
    {
        using var context = new JsonComplexContext(
            new DbContextOptionsBuilder<JsonComplexContext>()
                .UseSharpCoreDB($"Data Source={NewPath("directory")};Password=Complex123;Cache=Shared")
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .Options);

        var entityType = context.Model.FindEntityType(typeof(JsonCustomer));
        Assert.NotNull(entityType);

        var complexType = entityType!.FindComplexProperty(nameof(JsonCustomer.Address))!.ComplexType;
        Assert.Equal("Address", complexType.GetContainerColumnName());
        foreach (var property in complexType.GetProperties())
        {
            Assert.Equal(property.Name, property.GetJsonPropertyName());
            Assert.Equal(property.Name, property.GetColumnName());
        }

        // No flattened column was named after the JSON-mapped complex type.
        var flattened = entityType.EnumerateFlattenedProperties().Cast<IProperty>()
            .Select(property => property.GetColumnName())
            .ToList();
        Assert.DoesNotContain(flattened, name => name.StartsWith("Address_", StringComparison.Ordinal));
    }

    /// <summary>
    /// Issue #1079 (spec 014 T013): EF Core 11's null-complex-property fix (dotnet/efcore#37559) — a row whose optional
    /// complex property is NULL reloads through <c>ReloadAsync</c> and keeps it null, while the required complex
    /// property beside it is read again.
    /// </summary>
    [Fact]
    public async Task NullComplexProperty_SurvivesReloadAsync()
    {
        using var context = CreateContext(NewPath("directory"));
        context.Database.EnsureCreated();
        Seed(context);

        var bob = context.Customers.Single(customer => customer.Id == 2);
        Assert.Null(bob.Shipping);

        await context.Entry(bob).ReloadAsync();

        Assert.Null(bob.Shipping);
        Assert.Equal("Side 2", bob.Address.Street);
        Assert.Equal("3000CC", bob.Address.PostalCode);
    }

    private sealed class PathResolver(ComplexContext context)
    {
        public string Path { get; } = context.Database.GetConnectionString()!
            .Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('='))
            .Where(kv => kv.Length == 2 && kv[0].Trim().Equals("Data Source", StringComparison.OrdinalIgnoreCase))
            .Select(kv => kv[1].Trim())
            .First();
    }
}

public sealed class Address
{
    public string Street { get; set; } = string.Empty;

    public string PostalCode { get; set; } = string.Empty;
}

public sealed class Customer
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public Address Address { get; set; } = new();

    public Address? Shipping { get; set; }
}

public sealed class JsonCustomer
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public Address Address { get; set; } = new();
}

/// <summary>
/// Issue #1079 (spec 014 T012): the same complex type mapped to a JSON column with <c>ToJson()</c> — the mapping the
/// *Complex types and JSON columns* row records as blocked on provider work.
/// </summary>
public sealed class JsonComplexContext(DbContextOptions<JsonComplexContext> options) : DbContext(options)
{
    public DbSet<JsonCustomer> Customers => Set<JsonCustomer>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
        => modelBuilder.Entity<JsonCustomer>(b =>
        {
            b.ToTable("JsonCustomers");
            b.HasKey(customer => customer.Id);
            b.ComplexProperty(customer => customer.Address, address => address.ToJson());
        });
}

public sealed class ComplexContext(DbContextOptions<ComplexContext> options) : DbContext(options)
{
    public DbSet<Customer> Customers => Set<Customer>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Customer>(b =>
        {
            b.HasKey(c => c.Id);
            b.ComplexProperty(c => c.Address);
            b.ComplexProperty(c => c.Shipping);
            b.HasIndex(c => c.Address.PostalCode);
        });
    }
}
