// <copyright file="EfCore11MigrationClasses.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

// Issue #1079 (spec 014 T028): the two migrations are shaped the way EF Core 11 scaffolds them — a file-scoped
// namespace and a class named after the migration ID (_20261118152232_AddBlog), which is the EF 11 breaking change
// "scaffolded migration class names now include the migration ID" (dotnet/efcore#36066).
namespace SharpCoreDB.EntityFrameworkCore.Tests.Migrations.EfCore11;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

/// <summary>The EF 11-shaped migration applied by <c>Migrate()</c> in <c>EfCore11MigrationTests</c>.</summary>
[DbContext(typeof(EfCore11ShapedContext))]
[Migration("20261118152232_AddBlog")]
public partial class _20261118152232_AddBlog : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "EF11Blogs",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false),
                Name = table.Column<string>(type: "TEXT", nullable: true),
            },
            constraints: table => table.PrimaryKey("PK_EF11Blogs", x => x.Id));
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
        => migrationBuilder.DropTable(name: "EF11Blogs");
}

/// <summary>The migration whose model snapshot claims an older EF major version.</summary>
[DbContext(typeof(EfCore11StaleSnapshotContext))]
[Migration("20261118152233_AddWidget")]
public partial class _20261118152233_AddWidget : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "EF11Widgets",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false),
            },
            constraints: table => table.PrimaryKey("PK_EF11Widgets", x => x.Id));
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
        => migrationBuilder.DropTable(name: "EF11Widgets");
}

/// <summary>
/// The snapshot of that migration written by an EF Core 9 toolchain: <c>ProductVersion</c> 9.0.0 and its own model
/// (which differs from the context's, so EF Core detects pending model changes and reports the version instead of the
/// pending changes — the <c>OldMigrationVersionWarning</c> row of the matrix).
/// </summary>
[DbContext(typeof(EfCore11StaleSnapshotContext))]
internal class EfCore11StaleSnapshotContextModelSnapshot : ModelSnapshot
{
    /// <inheritdoc />
    public override string? LastMigrationId => "20261118152233_AddWidget";

    /// <inheritdoc />
    protected override void BuildModel(ModelBuilder modelBuilder)
    {
        modelBuilder.HasAnnotation("ProductVersion", "9.0.0");
        modelBuilder.Entity("EF11StaleWidget", b =>
        {
            b.Property<int>("Id");
            b.HasKey("Id");
            b.ToTable("StaleWidgets");
        });
    }
}
