// <copyright file="MultiWriterEfCoreTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore.Tests;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SharpCoreDB.EntityFrameworkCore;

/// <summary>
/// Issue #929: the EF Core provider dropped the connection string's <c>ConcurrencyMode</c> (its
/// <c>BuildDatabaseConfig</c> mapped only the dialect and the rowid mode), so
/// <c>UseSharpCoreDB("…;ConcurrencyMode=MultiWriter")</c> opened a new database as SingleWriter, and an EF transaction
/// on a multi-writer database called <c>IDatabase.BeginBatchUpdate()</c> — a silent no-op on <c>MvccTable</c>
/// (issue #927). These cases pin the mode through the EF provider: the multi-writer store is opened, EF transactions
/// roll back and commit for real, and the single-file layout with MultiWriter is refused with the engine's message.
/// </summary>
public sealed class MultiWriterEfCoreTests : IDisposable
{
    private readonly string _root;

    public MultiWriterEfCoreTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"scdb-ef929-{Guid.NewGuid():N}");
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
        catch (IOException)
        {
            // cleanup best-effort
        }
    }

    private string NewPath(string layout)
    {
        var path = Path.Combine(_root, layout == "single-file" ? $"items_{Guid.NewGuid():N}.scdb" : $"items_{Guid.NewGuid():N}");
        if (layout != "single-file")
        {
            Directory.CreateDirectory(path);
        }

        return path;
    }

    private static NoteContext CreateContext(string path) =>
        new(new DbContextOptionsBuilder<NoteContext>()
            .UseSharpCoreDB($"Data Source={path};Password=EfMultiWriter123;ConcurrencyMode=MultiWriter")
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);

    [Fact]
    public void MultiWriter_ConnectionString_OpensTheMvccStore_AndRowsSurviveAReopen()
    {
        var path = NewPath("directory");

        using (var context = CreateContext(path))
        {
            context.Database.EnsureCreated();
            context.Notes.Add(new Note { Id = "n1", Text = "kept" });
            context.SaveChanges();
        }

        // The multi-writer layout marker proves the request reached DatabaseConfig.ConcurrencyMode: a single-writer
        // open never writes it.
        Assert.True(File.Exists(Path.Combine(path, "mvcc.layout")));

        using var reopened = CreateContext(path);
        var row = reopened.Notes.AsNoTracking().Single(n => n.Id == "n1");
        Assert.Equal("kept", row.Text);
    }

    [Fact]
    public void EfTransaction_Rollback_UndoesTheInsert()
    {
        var path = NewPath("directory");
        using var context = CreateContext(path);
        context.Database.EnsureCreated();
        context.Notes.Add(new Note { Id = "n1", Text = "first" });
        context.SaveChanges();
        context.ChangeTracker.Clear();

        using (var transaction = context.Database.BeginTransaction())
        {
            context.Notes.Add(new Note { Id = "n2", Text = "rolled-back" });
            context.SaveChanges();
            transaction.Rollback();
        }

        context.ChangeTracker.Clear();
        Assert.Equal(new[] { "n1" }, context.Notes.AsNoTracking().Select(n => n.Id).ToArray());
    }

    [Fact]
    public void EfTransaction_Commit_KeepsTheInsert()
    {
        var path = NewPath("directory");
        using (var context = CreateContext(path))
        {
            context.Database.EnsureCreated();
            using (var transaction = context.Database.BeginTransaction())
            {
                context.Notes.Add(new Note { Id = "n1", Text = "committed" });
                context.SaveChanges();
                transaction.Commit();
            }
        }

        using var reopened = CreateContext(path);
        Assert.Equal("committed", reopened.Notes.AsNoTracking().Single(n => n.Id == "n1").Text);
    }

    [Fact]
    public void SingleFile_WithMultiWriter_IsRefusedWithTheEngineMessage()
    {
        var path = NewPath("single-file");
        var error = Record.Exception(() =>
        {
            using var context = CreateContext(path);
            context.Database.EnsureCreated();
        });

        Assert.NotNull(error);
        Assert.Contains("directory layout only", error!.GetBaseException().Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(path));
    }
}

/// <summary>A note with an explicit string key: an integer identity column is refused by <c>MvccTable</c> until the
/// AUTOINCREMENT phase lands (the EF model customizer makes every int/long PK server-generated).</summary>
public sealed class Note
{
    public string Id { get; set; } = string.Empty;

    public string Text { get; set; } = string.Empty;
}

internal sealed class NoteContext(DbContextOptions<NoteContext> options) : DbContext(options)
{
    public DbSet<Note> Notes => Set<Note>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Note>(builder =>
        {
            builder.ToTable("Notes");
            builder.HasKey(n => n.Id);
            builder.Property(n => n.Id).ValueGeneratedNever();
            builder.Property(n => n.Text);
        });
    }
}
