// <copyright file="JsonColumnTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore.Tests;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using SharpCoreDB.EntityFrameworkCore;

/// <summary>
/// Issue #1082 (spec 014, the rest of #1078): a complex type mapped to JSON with <c>ToJson()</c> — one
/// <c>json</c> column (the engine's declared column type of issue #957) instead of the flattened column set of #945,
/// JSON path reads through the engine's tier-0 <c>json_extract</c> (issue #953), and the engine's refusal of a
/// malformed document at write time. Pinned on both database layouts.
/// </summary>
public sealed class JsonColumnTests : IDisposable
{
    private readonly string _root;

    public JsonColumnTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"scdb-ef1082-{Guid.NewGuid():N}");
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
        Path.Combine(_root, mode == "single-file" ? $"json_{Guid.NewGuid():N}.scdb" : $"json_{Guid.NewGuid():N}");

    private static JsonColumnContext CreateContext(string path) => new(
        new DbContextOptionsBuilder<JsonColumnContext>()
            .UseSharpCoreDB($"Data Source={path};Password=JsonColumn123;Cache=Shared")
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);

    private static void Seed(JsonColumnContext context)
    {
        context.Accounts.AddRange(
            new JsonAccount
            {
                Id = 1,
                Name = "ann",
                Contact = new JsonContact
                {
                    City = "Antwerp",
                    Zip = 2000,
                    Note = "head office",
                    Geo = new JsonGeo { Latitude = 51.2194, Longitude = 4.4025 },
                },
                Billing = new JsonBilling { Iban = "BE68 5390 0754 7034" },
            },
            new JsonAccount
            {
                Id = 2,
                Name = "bob",
                Contact = new JsonContact { City = "Ghent", Zip = 9000, Note = null, Geo = null },
                Billing = new JsonBilling { Iban = "BE71 0961 2345 6769" },
            },
            new JsonAccount { Id = 3, Name = "cid", Contact = null, Billing = new JsonBilling { Iban = "BE00 0000" } });
        context.SaveChanges();
    }

    /// <summary>
    /// A <c>ToJson()</c> complex type round-trips: inserted as one document, read back member by member, projected
    /// and filtered on a JSON path — on both layouts.
    /// </summary>
    /// <param name="mode">The database layout (<c>directory</c> or <c>single-file</c>).</param>
    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void JsonComplexType_RoundTrips_InsertReadProjectionAndFilter(string mode)
    {
        string path = NewPath(mode);
        using (var context = CreateContext(path))
        {
            context.Database.EnsureCreated();
            Seed(context);
        }

        using var read = CreateContext(path);

        var ann = read.Accounts.AsNoTracking().Single(a => a.Id == 1);
        Assert.Equal("Antwerp", ann.Contact!.City);
        Assert.Equal(2000, ann.Contact.Zip);
        Assert.Equal("head office", ann.Contact.Note);
        Assert.NotNull(ann.Contact.Geo);
        Assert.Equal(51.2194, ann.Contact.Geo!.Latitude, 4);
        Assert.Equal("BE68 5390 0754 7034", ann.Billing.Iban);

        // A JSON null member reads as null, and so does a whole JSON document that is NULL.
        var bob = read.Accounts.AsNoTracking().Single(a => a.Id == 2);
        Assert.Equal("Ghent", bob.Contact!.City);
        Assert.Null(bob.Contact.Note);
        Assert.Null(bob.Contact.Geo);

        var cid = read.Accounts.AsNoTracking().Single(a => a.Id == 3);
        Assert.Null(cid.Contact);

        // Projection of one JSON member.
        var cities = read.Accounts
            .AsNoTracking()
            .Where(a => a.Id <= 2)
            .OrderBy(a => a.Id)
            .Select(a => a.Contact!.City)
            .ToList();
        Assert.Equal(["Antwerp", "Ghent"], cities);

        // A predicate over a JSON path: json_extract in the WHERE, the rows the document holds.
        var antwerp = read.Accounts.AsNoTracking().Where(a => a.Contact!.City == "Antwerp").Select(a => a.Name).ToList();
        Assert.Equal(["ann"], antwerp);

        var zipped = read.Accounts.AsNoTracking().Where(a => a.Contact!.Zip == 9000).Select(a => a.Id).ToList();
        Assert.Equal([2], zipped);
    }

    /// <summary>
    /// An update of a member of the JSON-mapped complex type rewrites the document in its column, and the change is
    /// what a fresh read sees — on both layouts.
    /// </summary>
    /// <param name="mode">The database layout.</param>
    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void JsonComplexType_Update_WritesTheDocument(string mode)
    {
        string path = NewPath(mode);
        using (var context = CreateContext(path))
        {
            context.Database.EnsureCreated();
            Seed(context);
        }

        using (var write = CreateContext(path))
        {
            var ann = write.Accounts.Single(a => a.Id == 1);
            ann.Contact!.City = "Brussels";
            ann.Contact.Geo = new JsonGeo { Latitude = 50.8503, Longitude = 4.3517 };
            write.SaveChanges();
        }

        using var read = CreateContext(path);
        var updated = read.Accounts.AsNoTracking().Single(a => a.Id == 1);
        Assert.Equal("Brussels", updated.Contact!.City);
        Assert.Equal(2000, updated.Contact.Zip);
        Assert.Equal(50.8503, updated.Contact.Geo!.Latitude, 4);

        // The predicate finds the row by the new value of the JSON path, and not by the old one.
        Assert.Equal(["ann"], read.Accounts.AsNoTracking().Where(a => a.Contact!.City == "Brussels").Select(a => a.Name).ToList());
        Assert.Empty(read.Accounts.AsNoTracking().Where(a => a.Contact!.City == "Antwerp").Select(a => a.Name).ToList());
    }

    /// <summary>
    /// The JSON-mapped complex type is one column named after the complex property, of the engine's declared
    /// <c>json</c> type — never the flattened <c>Contact_City</c> set of issue #945 — and the engine reports it as
    /// <c>json</c> in <c>information_schema.columns</c>.
    /// </summary>
    /// <param name="mode">The database layout.</param>
    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void JsonComplexType_IsOneJsonColumn_NotTheFlattenedSet(string mode)
    {
        using var context = CreateContext(NewPath(mode));
        context.Database.EnsureCreated();

        var entityType = context.Model.FindEntityType(typeof(JsonAccount));
        Assert.NotNull(entityType);
        var columns = entityType!.GetProperties().Select(p => p.GetColumnName()).ToList();
        Assert.Equal(["Id", "Name"], columns);

        // Issue #945's flattened naming still holds for the complex type that is not mapped to JSON, and the
        // JSON-mapped one contributes no flattened column at all.
        var flattened = entityType.EnumerateFlattenedProperties().Cast<IProperty>()
            .Select(p => p.GetColumnName())
            .ToList();
        Assert.Contains("Billing_Iban", flattened);
        Assert.DoesNotContain(flattened, name => name.StartsWith("Contact_", StringComparison.Ordinal));

        var complexType = entityType.FindComplexProperty(nameof(JsonAccount.Contact))!.ComplexType;
        Assert.Equal("Contact", complexType.GetContainerColumnName());
        foreach (var property in complexType.GetProperties())
        {
            // #945 named a complex type's columns Address_City; a JSON-mapped one carries the JSON property name
            // instead, because the two cannot both be configured (the container column is the document).
            Assert.Equal(property.Name, property.GetJsonPropertyName());
            Assert.Equal(property.Name, property.GetColumnName());
        }

        var connection = (SharpCoreDB.EntityFrameworkCore.Storage.SharpCoreDBConnection)context.Database.GetDbConnection();
        connection.Open();
        var column = Assert.Single(((System.Collections.IEnumerable)connection.DbInstance!.ExecuteQuery(
                "SELECT column_name, data_type FROM information_schema.columns " +
                "WHERE table_name = 'Accounts' AND column_name = 'Contact'"))
            .Cast<System.Collections.Generic.IDictionary<string, object>>());
        Assert.Equal("json", Convert.ToString(column["data_type"]));

        // The DDL the creator emitted names the column's declared type, so the engine validates every write.
        var ddl = Assert.Single(((System.Collections.IEnumerable)connection.DbInstance.ExecuteQuery(
                "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'Accounts'"))
            .Cast<System.Collections.Generic.IDictionary<string, object>>());
        Assert.Contains("Contact json", Convert.ToString(ddl["sql"]), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Billing_Iban TEXT", Convert.ToString(ddl["sql"]), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The SQL of a JSON read is pinned. An entity read selects the whole document (<c>"a"."Contact"</c>) and EF
    /// materializes it with its JSON reader; a read of one member — a projection or a predicate — is a
    /// <c>json_extract(column, '$.Member')</c>, which is what EF Core's <c>JsonScalarExpression</c> becomes on this
    /// provider.
    /// </summary>
    [Fact]
    public void JsonPathReads_ArePinnedByToQueryString()
    {
        using var context = CreateContext(NewPath("directory"));
        context.Database.EnsureCreated();

        string entity = context.Accounts.Where(a => a.Id == 1).ToQueryString();
        Assert.Contains("\"a\".\"Contact\"", entity, StringComparison.Ordinal);
        Assert.DoesNotContain("json_extract", entity, StringComparison.OrdinalIgnoreCase);

        string projected = context.Accounts.Select(a => a.Contact!.City).ToQueryString();
        Assert.Contains("json_extract(\"a\".\"Contact\", '$.City')", projected, StringComparison.Ordinal);

        string filtered = context.Accounts.Where(a => a.Contact!.City == "Antwerp").ToQueryString();
        Assert.Contains("WHERE json_extract(\"a\".\"Contact\", '$.City') = 'Antwerp'", filtered, StringComparison.Ordinal);

        string byZip = context.Accounts.Where(a => a.Contact!.Zip == 9000).ToQueryString();
        Assert.Contains("json_extract(\"a\".\"Contact\", '$.Zip') = 9000", byZip, StringComparison.Ordinal);
    }

    /// <summary>
    /// The engine refuses a document that is not JSON at write time — the <c>json</c> column type of issue #957 —
    /// so a malformed value never lands in the column, on INSERT or on UPDATE, on both layouts.
    /// </summary>
    /// <param name="mode">The database layout.</param>
    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void MalformedDocument_IsRefusedByTheEngineAtWriteTime(string mode)
    {
        using var context = CreateContext(NewPath(mode));
        context.Database.EnsureCreated();
        Seed(context);

        var connection = (SharpCoreDB.EntityFrameworkCore.Storage.SharpCoreDBConnection)context.Database.GetDbConnection();
        connection.Open();

        var refusedInsert = Assert.ThrowsAny<Exception>(
            () => connection.DbInstance!.ExecuteSQL(
                "INSERT INTO Accounts (Id, Name, Billing_Iban, Contact) VALUES (9, 'dan', 'BE00', '{\"City\":')"));
        Assert.Contains("malformed JSON", refusedInsert.Message, StringComparison.OrdinalIgnoreCase);

        var refusedUpdate = Assert.ThrowsAny<Exception>(
            () => connection.DbInstance!.ExecuteSQL("UPDATE Accounts SET Contact = 'not json' WHERE Id = 1"));
        Assert.Contains("malformed JSON", refusedUpdate.Message, StringComparison.OrdinalIgnoreCase);

        // The row is untouched: the document it was seeded with is still there.
        var row = Assert.Single(((System.Collections.IEnumerable)connection.DbInstance!.ExecuteQuery(
                "SELECT Contact FROM Accounts WHERE Id = 1"))
            .Cast<System.Collections.Generic.IDictionary<string, object>>());
        Assert.Contains("\"City\":\"Antwerp\"", Convert.ToString(row["Contact"]), StringComparison.Ordinal);
    }
}

/// <summary>A complex type mapped to a JSON column with <c>ToJson()</c> (issue #1082).</summary>
public sealed class JsonContact
{
    public string City { get; set; } = string.Empty;

    public int Zip { get; set; }

    public string? Note { get; set; }

    public JsonGeo? Geo { get; set; }
}

/// <summary>A complex type nested inside the JSON document's own (a JSON object, not a column).</summary>
public sealed class JsonGeo
{
    public double Latitude { get; set; }

    public double Longitude { get; set; }
}

/// <summary>A complex type of the same entity that is NOT mapped to JSON: the flattened columns of issue #945.</summary>
public sealed class JsonBilling
{
    public string Iban { get; set; } = string.Empty;
}

/// <summary>The entity carrying the JSON-mapped complex type.</summary>
public sealed class JsonAccount
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public JsonContact? Contact { get; set; }

    public JsonBilling Billing { get; set; } = new();
}

/// <summary>The context of <see cref="JsonColumnTests"/>: one <c>ToJson()</c> complex property beside a flattened one.</summary>
public sealed class JsonColumnContext(DbContextOptions<JsonColumnContext> options) : DbContext(options)
{
    public DbSet<JsonAccount> Accounts => Set<JsonAccount>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<JsonAccount>(b =>
        {
            b.HasKey(a => a.Id);
            b.ComplexProperty(a => a.Billing);
            b.ComplexProperty(a => a.Contact, contact => contact.ToJson());
        });
    }
}
