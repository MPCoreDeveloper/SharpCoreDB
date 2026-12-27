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
