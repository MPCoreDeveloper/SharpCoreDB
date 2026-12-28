// <copyright file="TemporalPeriodClrPropertyTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore.Tests.Temporal;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using SharpCoreDB.EntityFrameworkCore;

/// <summary>
/// Issue #947: the EF Core 11 temporal shape — <c>ToTable("Employees", b =&gt; b.IsTemporal(t =&gt; { }))</c> with the
/// lambda <c>t.HasPeriodStart(e =&gt; e.PeriodStart)</c> / <c>t.HasPeriodEnd(e =&gt; e.PeriodEnd)</c> — maps the period
/// columns to regular CLR properties, and <c>TemporalPeriodPropertyBuilder.IsHidden(false)</c> makes the period
/// columns join the entity <c>SELECT</c> (they are hidden by default). The <c>PropertyBuilder</c> chain of #802 keeps
/// its annotations and its behaviour.
/// </summary>
public sealed class TemporalPeriodClrPropertyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb-947-{Guid.NewGuid():N}");

    public TemporalPeriodClrPropertyTests() => Directory.CreateDirectory(_root);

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
        Path.Combine(_root, mode == "single-file" ? $"t947_{Guid.NewGuid():N}.scdb" : $"t947_{Guid.NewGuid():N}");

    private static TemporalClrDbContext CreateContext(string path) => new(
        new DbContextOptionsBuilder<TemporalClrDbContext>()
            .UseSharpCoreDB($"Data Source={path};Password=Temporal947pw123;Cache=Shared")
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);

    private static string SelectList(string sql)
    {
        var start = sql.IndexOf("SELECT ", StringComparison.Ordinal) + "SELECT ".Length;
        var end = sql.IndexOf("\nFROM ", start, StringComparison.Ordinal);
        return end < 0 ? sql[start..] : sql[start..end];
    }

    [Fact]
    public void LambdaConfiguration_WritesTheSameAnnotationsAsThePropertyBuilderChain()
    {
        using var chainContext = new TemporalChainDbContext(
            new DbContextOptionsBuilder<TemporalChainDbContext>()
                .UseSharpCoreDB($"Data Source={NewPath("single-file")};Password=Temporal947pw123;Cache=Shared")
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .Options);
        using var lambdaContext = CreateContext(NewPath("single-file"));

        foreach (var (model, entityType) in new (IModel Model, Type Entity)[]
        {
            (chainContext.Model, typeof(TemporalProduct)),
            (lambdaContext.Model, typeof(TemporalEmployee)),
        })
        {
            var entity = model.FindEntityType(entityType)!;
            var isTemporal = entity.FindAnnotation(SharpCoreDBTemporalPropertyExtensions.TemporalAnnotation)?.Value;
            Assert.True(isTemporal is true, $"{entityType.Name} must be marked temporal by the model customizer");

            var start = entity.FindProperty("PeriodStart")!;
            var end = entity.FindProperty("PeriodEnd")!;
            Assert.Equal(
                SharpCoreDBTemporalPropertyExtensions.PeriodStart,
                start.FindAnnotation(SharpCoreDBTemporalPropertyExtensions.PeriodAnnotation)?.Value);
            Assert.Equal(
                SharpCoreDBTemporalPropertyExtensions.PeriodEnd,
                end.FindAnnotation(SharpCoreDBTemporalPropertyExtensions.PeriodAnnotation)?.Value);
            Assert.Equal(ValueGenerated.OnAddOrUpdate, start.ValueGenerated);
            Assert.Equal(ValueGenerated.OnAddOrUpdate, end.ValueGenerated);
            Assert.Equal(PropertySaveBehavior.Ignore, start.GetBeforeSaveBehavior());
            Assert.Equal(PropertySaveBehavior.Ignore, start.GetAfterSaveBehavior());
            Assert.Equal(PropertySaveBehavior.Ignore, end.GetBeforeSaveBehavior());
            Assert.Equal(PropertySaveBehavior.Ignore, end.GetAfterSaveBehavior());
        }

        // Issue #947: the EF Core 11 shape hides the period columns by default, the chained form leaves them visible.
        var lambdaEntity = lambdaContext.Model.FindEntityType(typeof(TemporalEmployee))!;
        Assert.True(SharpCoreDBTemporalPropertyExtensions.IsHidden(lambdaEntity.FindProperty("PeriodStart")!));
        Assert.True(SharpCoreDBTemporalPropertyExtensions.IsHidden(lambdaEntity.FindProperty("PeriodEnd")!));
        var chainEntity = chainContext.Model.FindEntityType(typeof(TemporalProduct))!;
        Assert.False(SharpCoreDBTemporalPropertyExtensions.IsHidden(chainEntity.FindProperty("PeriodStart")!));

        // IsHidden(false) opts the period column out of hiding.
        var visible = lambdaContext.Model.FindEntityType(typeof(VisibleTemporalEmployee))!;
        Assert.False(SharpCoreDBTemporalPropertyExtensions.IsHidden(visible.FindProperty("PeriodStart")!));
        Assert.False(SharpCoreDBTemporalPropertyExtensions.IsHidden(visible.FindProperty("PeriodEnd")!));
    }

    [Theory]
    [InlineData("single-file")]
    [InlineData("directory")]
    public async Task EnsureCreated_CreatesTheHistoryTable_AndUpdatesWriteHistoryRows(string mode)
    {
        var path = NewPath(mode);
        using (var context = CreateContext(path))
        {
            await context.Database.EnsureCreatedAsync();
            context.Employees.Add(new TemporalEmployee { Id = 1, Name = "ann", Salary = 10m });
            await context.SaveChangesAsync();

            var employee = await context.Employees.SingleAsync(e => e.Id == 1);
            employee.Salary = 20m;
            await context.SaveChangesAsync();
        }

        // Reopen: the history table keeps answering after the database is closed and opened again.
        using (var reopened = CreateContext(path))
        {
            var all = await reopened.Employees.TemporalAll().AsNoTracking().ToListAsync();
            Assert.Equal(2, all.Count);
            Assert.Contains(all, e => e.Salary == 10m);
            Assert.Contains(all, e => e.Salary == 20m);

            var current = await reopened.Employees.AsNoTracking().SingleAsync(e => e.Id == 1);
            Assert.Equal(20m, current.Salary);
        }
    }

    [Fact]
    public async Task PeriodProperty_RoundTripsAsARegularClrProperty()
    {
        var path = NewPath("single-file");
        using var context = CreateContext(path);
        await context.Database.EnsureCreatedAsync();

        // A user-assigned period value is never sent in INSERT: the provider stamps the open period.
        context.VisibleEmployees.Add(new VisibleTemporalEmployee
        {
            Id = 1,
            Name = "bob",
            PeriodStart = new DateTime(1990, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            PeriodEnd = new DateTime(1991, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        });
        await context.SaveChangesAsync();

        using var verify = CreateContext(path);
        var reloaded = await verify.VisibleEmployees.SingleAsync(e => e.Id == 1);
        Assert.True(reloaded.PeriodStart.Year >= 2020, $"PeriodStart was not read back: {reloaded.PeriodStart:O}");
        Assert.Equal(9999, reloaded.PeriodEnd.Year);
        Assert.Equal("bob", reloaded.Name);
    }

    [Fact]
    public async Task OrderByAndWhere_OnThePeriodProperty_TranslateToSql()
    {
        var path = NewPath("single-file");
        using var context = CreateContext(path);
        await context.Database.EnsureCreatedAsync();
        context.VisibleEmployees.Add(new VisibleTemporalEmployee { Id = 1, Name = "ann" });
        context.VisibleEmployees.Add(new VisibleTemporalEmployee { Id = 2, Name = "bob" });
        await context.SaveChangesAsync();

        var pointInTime = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var ordered = context.VisibleEmployees
            .Where(e => e.PeriodStart > pointInTime)
            .OrderBy(e => e.PeriodStart)
            .ThenByDescending(e => e.PeriodEnd);
        var sql = ordered.ToQueryString();
        Assert.Contains("\"PeriodStart\" >", sql, StringComparison.Ordinal);
        var orderBy = sql[sql.IndexOf("ORDER BY", StringComparison.Ordinal)..];
        Assert.Contains("\"PeriodStart\"", orderBy, StringComparison.Ordinal);
        Assert.Contains("\"PeriodEnd\" DESC", orderBy, StringComparison.Ordinal);

        var rows = await ordered.AsNoTracking().ToListAsync();
        Assert.Equal(["ann", "bob"], rows.Select(r => r.Name).ToArray());

        var projected = await context.VisibleEmployees
            .OrderBy(e => e.Id)
            .Select(e => new { e.Id, e.PeriodStart })
            .ToListAsync();
        Assert.Equal(2, projected.Count);
        Assert.All(projected, p => Assert.True(p.PeriodStart.Year >= 2020));

        var scalarSql = context.VisibleEmployees.OrderBy(e => e.Id).Select(e => e.PeriodStart).ToQueryString();
        Assert.Contains("\"PeriodStart\"", SelectList(scalarSql), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TemporalAllAndAsOf_AnswerForTheClrPeriodModel()
    {
        var path = NewPath("single-file");
        using var context = CreateContext(path);
        await context.Database.EnsureCreatedAsync();

        context.Employees.Add(new TemporalEmployee { Id = 1, Name = "ann", Salary = 10m });
        await context.SaveChangesAsync();

        var pointInTime = DateTime.UtcNow;
        await Task.Delay(25);
        var employee = await context.Employees.SingleAsync(e => e.Id == 1);
        employee.Salary = 20m;
        await context.SaveChangesAsync();

        using var reader = CreateContext(path);
        var all = await reader.Employees.TemporalAll().AsNoTracking().ToListAsync();
        Assert.Equal(2, all.Count);
        Assert.Contains(all, e => e.Salary == 10m);
        Assert.Single(all, e => e.Salary == 20m);

        using var asOf = CreateContext(path);
        var atPoint = await asOf.Employees.TemporalAsOf(pointInTime).AsNoTracking().SingleAsync();
        Assert.Equal(10m, atPoint.Salary);

        // The period predicate filters in SQL over the real period columns of both temporal branches.
        var asOfSql = asOf.Employees.TemporalAsOf(pointInTime).ToQueryString();
        Assert.Contains("SELECT * FROM Employees_History", asOfSql, StringComparison.Ordinal);
        Assert.Contains("\"PeriodStart\" <=", asOfSql, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IsHiddenFalse_IncludesThePeriodColumnsInTheEntitySelect_DefaultDoesNot()
    {
        var path = NewPath("single-file");
        using var context = CreateContext(path);
        await context.Database.EnsureCreatedAsync();
        context.Employees.Add(new TemporalEmployee { Id = 1, Name = "hidden" });
        context.VisibleEmployees.Add(new VisibleTemporalEmployee { Id = 1, Name = "visible" });
        await context.SaveChangesAsync();

        // Hidden (the EF Core 11 default): the period columns are replaced by their default value in the entity SELECT.
        var hiddenSql = context.Employees.ToQueryString();
        var hiddenSelect = SelectList(hiddenSql);
        Assert.DoesNotContain("\".\"PeriodStart\"", hiddenSelect, StringComparison.Ordinal);
        Assert.DoesNotContain("\".\"PeriodEnd\"", hiddenSelect, StringComparison.Ordinal);
        Assert.Contains("AS \"PeriodStart\"", hiddenSelect, StringComparison.Ordinal);
        Assert.Contains("AS \"PeriodEnd\"", hiddenSelect, StringComparison.Ordinal);
        Assert.Contains("\".\"Id\"", hiddenSelect, StringComparison.Ordinal);

        // Visible (IsHidden(false)): the period columns join the entity SELECT.
        var visibleSql = context.VisibleEmployees.ToQueryString();
        var visibleSelect = SelectList(visibleSql);
        Assert.Contains("\"PeriodStart\"", visibleSelect, StringComparison.Ordinal);
        Assert.Contains("\"PeriodEnd\"", visibleSelect, StringComparison.Ordinal);

        // Materialization follows the projection: hidden keeps the CLR default, visible reads the stamped period.
        using var verify = CreateContext(path);
        var hidden = await verify.Employees.AsNoTracking().SingleAsync(e => e.Id == 1);
        Assert.Equal(DateTime.MinValue, hidden.PeriodStart);
        Assert.Equal(DateTime.MinValue, hidden.PeriodEnd);
        var visible = await verify.VisibleEmployees.AsNoTracking().SingleAsync(e => e.Id == 1);
        Assert.True(visible.PeriodStart.Year >= 2020);
        Assert.Equal(9999, visible.PeriodEnd.Year);

        // A hidden period column still filters and orders in SQL over the real column.
        var filtered = verify.Employees
            .Where(e => e.PeriodStart > new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc))
            .OrderBy(e => e.PeriodEnd);
        var filteredSql = filtered.ToQueryString();
        Assert.Contains("\"PeriodStart\" >", filteredSql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY", filteredSql, StringComparison.Ordinal);
        Assert.Single(await filtered.AsNoTracking().ToListAsync());
    }

    [Fact]
    public void LambdaConfiguration_WithoutEndPeriod_IsRejected()
    {
        using var context = new TemporalHalfClrDbContext(
            new DbContextOptionsBuilder<TemporalHalfClrDbContext>()
                .UseSharpCoreDB($"Data Source={NewPath("single-file")};Password=Temporal947pw123;Cache=Shared")
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .Options);

        var error = Assert.Throws<InvalidOperationException>(() => context.Model);
        Assert.Contains("HasPeriodEnd", error.Message, StringComparison.Ordinal);
    }
}
