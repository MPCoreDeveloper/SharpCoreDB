// <copyright file="SharpCoreDBMigrationsSqlGeneratorTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.EntityFrameworkCore.Tests.Migrations;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

// Issue #1035: HasVectorIndex is marked experimental (SCDB9105) - this suite is the documented opt-in.
#pragma warning disable SCDB9105

public class SharpCoreDBMigrationsSqlGeneratorTests
{
    private sealed class MigrationDbContext : DbContext
    {
        public DbSet<UserRow> Users => Set<UserRow>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            optionsBuilder
                .UseSharpCoreDB("Data Source=ef_migrations_test.db;Password=TestPassword123")
                // A suite this size creates more than twenty internal service providers; the warning is EF's, not this test's.
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        }
    }

    private sealed class UserRow
    {
        public int Id { get; set; }
        public int Score { get; set; }
        public int Version { get; set; }
    }

    private sealed class BlogRow
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public List<PostRow> Posts { get; set; } = [];
    }

    private sealed class PostRow
    {
        public int Id { get; set; }
        public int BlogId { get; set; }
        public BlogRow? Blog { get; set; }
    }

    /// <summary>
    /// A model whose relationship carries an ordinary, constrained foreign key.
    /// </summary>
    private sealed class RelatedDbContext : DbContext
    {
        public DbSet<BlogRow> Blogs => Set<BlogRow>();

        public DbSet<PostRow> Posts => Set<PostRow>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            optionsBuilder
                .UseSharpCoreDB("Data Source=ef_migrations_related_test.db;Password=TestPassword123")
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        }
    }

    /// <summary>
    /// The same relationship with <c>ExcludeForeignKeyFromMigrations()</c>, which keeps the foreign key out of
    /// migrations.
    /// </summary>
    private sealed class ExcludedForeignKeyDbContext : DbContext
    {
        public DbSet<BlogRow> Blogs => Set<BlogRow>();

        public DbSet<PostRow> Posts => Set<PostRow>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            optionsBuilder
                .UseSharpCoreDB("Data Source=ef_migrations_excluded_fk_test.db;Password=TestPassword123")
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<PostRow>()
                .HasOne(post => post.Blog)
                .WithMany(blog => blog.Posts)
                .HasForeignKey(post => post.BlogId)
                .ExcludeForeignKeyFromMigrations();
        }
    }

    /// <summary>
    /// The same relationship marked <c>IsConstrained(false)</c>: the key is not enforced by the database, so a
    /// migration declares no constraint for it.
    /// </summary>
    private sealed class NonConstrainedForeignKeyDbContext : DbContext
    {
        public DbSet<BlogRow> Blogs => Set<BlogRow>();

        public DbSet<PostRow> Posts => Set<PostRow>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            optionsBuilder
                .UseSharpCoreDB("Data Source=ef_migrations_nonconstrained_fk_test.db;Password=TestPassword123")
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<PostRow>()
                .HasOne(post => post.Blog)
                .WithMany(blog => blog.Posts)
                .HasForeignKey(post => post.BlogId)
                .IsConstrained(false);
        }
    }

    /// <summary>
    /// A model holding the renamed, unique index a <c>RenameIndexOperation</c> recreates.
    /// </summary>
    private sealed class IndexedDbContext : DbContext
    {
        public DbSet<UserRow> Users => Set<UserRow>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            optionsBuilder
                .UseSharpCoreDB("Data Source=ef_migrations_indexed_test.db;Password=TestPassword123")
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<UserRow>()
                .HasIndex(row => row.Score)
                .HasDatabaseName("IX_Users_TotalScore")
                .IsUnique();
        }
    }

    /// <summary>
    /// Issue #1035: a model holding a vector index (<c>HasVectorIndex</c>) — the migrations model differ turns it into
    /// a <c>CreateIndexOperation</c> carrying the algorithm, and the generator emits the engine's CREATE VECTOR INDEX.
    /// </summary>
    private sealed class VectorDbContext : DbContext
    {
        public DbSet<VectorRow> VectorRows => Set<VectorRow>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            optionsBuilder
                .UseSharpCoreDB("Data Source=ef_migrations_vector_test.db;Password=TestPassword123")
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<VectorRow>(b =>
            {
                b.HasKey(row => row.Id);
                b.HasVectorIndex(row => row.Embedding, "HNSW");
            });
        }
    }

    private sealed class VectorRow
    {
        public int Id { get; set; }

        public float[] Embedding { get; set; } = [];
    }

    [Fact]
    public void Generate_WithInsertDataOperation_UsesInsertOrReplace()
    {
        // Arrange
        using var context = new MigrationDbContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();

        var operation = new InsertDataOperation
        {
            Table = "Users",
            Columns = ["Id", "Score"],
            Values = new object[,] { { 1, 10 } },
        };

        // Act
        var commands = generator.Generate([operation], context.Model);
        var sql = string.Join("\n", commands.Select(c => c.CommandText));

        // Assert
        Assert.Contains("INSERT OR REPLACE INTO", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Users", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Id", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Score", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("VALUES", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Generate_WithMultiRowInsertDataOperation_EmitsMultipleValueTuples()
    {
        // Arrange
        using var context = new MigrationDbContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();

        var operation = new InsertDataOperation
        {
            Table = "Users",
            Columns = ["Id", "Score", "Version"],
            Values = new object[,] { { 1, 10, 1 }, { 2, 20, 1 } },
        };

        // Act
        var commands = generator.Generate([operation], context.Model);
        var sql = string.Join("\n", commands.Select(c => c.CommandText));

        // Assert
        Assert.Contains("INSERT OR REPLACE INTO", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("(1, 10, 1), (2, 20, 1)", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Generate_WithAddPrimaryKeyOperation_EmitsAddConstraintPrimaryKey()
    {
        // Arrange
        using var context = new MigrationDbContext();

        var operation = new AddPrimaryKeyOperation
        {
            Name = "PK_Users",
            Table = "Users",
            Columns = ["Id"],
        };

        // Act
        var sql = Generate(context, operation);

        // Assert
        Assert.Contains(
            "ALTER TABLE \"Users\" ADD CONSTRAINT \"PK_Users\" PRIMARY KEY (\"Id\")",
            sql,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_WithUnnamedAddPrimaryKeyOperation_OmitsTheConstraintName()
    {
        // Arrange
        using var context = new MigrationDbContext();

        var operation = new AddPrimaryKeyOperation
        {
            Table = "Users",
            Columns = ["Id", "Version"],
        };

        // Act
        var sql = Generate(context, operation);

        // Assert
        Assert.Contains(
            "ALTER TABLE \"Users\" ADD PRIMARY KEY (\"Id\", \"Version\")",
            sql,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_WithDropPrimaryKeyOperation_EmitsDropConstraint()
    {
        // Arrange
        using var context = new MigrationDbContext();

        var operation = new DropPrimaryKeyOperation
        {
            Name = "PK_Users",
            Table = "Users",
        };

        // Act
        var sql = Generate(context, operation);

        // Assert
        Assert.Contains(
            "ALTER TABLE \"Users\" DROP CONSTRAINT \"PK_Users\"",
            sql,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_WithUnnamedDropPrimaryKeyOperation_DropsTheEnginePrimaryKeyName()
    {
        // Arrange
        using var context = new MigrationDbContext();

        var operation = new DropPrimaryKeyOperation { Table = "Users" };

        // Act
        var sql = Generate(context, operation);

        // Assert
        Assert.Contains(
            "ALTER TABLE \"Users\" DROP CONSTRAINT \"PRIMARY_KEY:Users\"",
            sql,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_WithAddForeignKeyOperation_EmitsReferencesWithReferentialActions()
    {
        // Arrange
        using var context = new MigrationDbContext();

        var operation = new AddForeignKeyOperation
        {
            Name = "FK_Posts_Blogs_BlogId",
            Table = "Posts",
            PrincipalTable = "Blogs",
            Columns = ["BlogId"],
            PrincipalColumns = ["Id"],
            OnDelete = ReferentialAction.Cascade,
            OnUpdate = ReferentialAction.NoAction,
        };

        // Act
        var sql = Generate(context, operation);

        // Assert
        Assert.Contains(
            "ALTER TABLE \"Posts\" ADD CONSTRAINT \"FK_Posts_Blogs_BlogId\" FOREIGN KEY (\"BlogId\") " +
            "REFERENCES \"Blogs\" (\"Id\")",
            sql,
            StringComparison.Ordinal);
        Assert.Contains("ON DELETE CASCADE", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ON UPDATE", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_WithDropForeignKeyOperation_EmitsDropConstraint()
    {
        // Arrange
        using var context = new MigrationDbContext();

        var operation = new DropForeignKeyOperation
        {
            Name = "FK_Posts_Blogs_BlogId",
            Table = "Posts",
        };

        // Act
        var sql = Generate(context, operation);

        // Assert
        Assert.Contains(
            "ALTER TABLE \"Posts\" DROP CONSTRAINT \"FK_Posts_Blogs_BlogId\"",
            sql,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_WithAddUniqueConstraintOperation_EmitsUniqueConstraint()
    {
        // Arrange
        using var context = new MigrationDbContext();

        var operation = new AddUniqueConstraintOperation
        {
            Name = "AK_Users_Score_Version",
            Table = "Users",
            Columns = ["Score", "Version"],
        };

        // Act
        var sql = Generate(context, operation);

        // Assert
        Assert.Contains(
            "ALTER TABLE \"Users\" ADD CONSTRAINT \"AK_Users_Score_Version\" UNIQUE (\"Score\", \"Version\")",
            sql,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_WithDropUniqueConstraintOperation_EmitsDropConstraint()
    {
        // Arrange
        using var context = new MigrationDbContext();

        var operation = new DropUniqueConstraintOperation
        {
            Name = "AK_Users_Score_Version",
            Table = "Users",
        };

        // Act
        var sql = Generate(context, operation);

        // Assert
        Assert.Contains(
            "ALTER TABLE \"Users\" DROP CONSTRAINT \"AK_Users_Score_Version\"",
            sql,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_WithRenameColumnOperation_EmitsRenameColumn()
    {
        // Arrange
        using var context = new MigrationDbContext();

        var operation = new RenameColumnOperation
        {
            Table = "Users",
            Name = "Score",
            NewName = "TotalScore",
        };

        // Act
        var sql = Generate(context, operation);

        // Assert
        Assert.Contains(
            "ALTER TABLE \"Users\" RENAME COLUMN \"Score\" TO \"TotalScore\"",
            sql,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_WithRenameIndexOperation_RecreatesTheIndexFromTheModel()
    {
        // Arrange
        using var context = new IndexedDbContext();

        var operation = new RenameIndexOperation
        {
            Table = "Users",
            Name = "IX_Users_Score",
            NewName = "IX_Users_TotalScore",
        };

        // Act
        var commands = CreateGenerator(context).Generate([operation], context.Model);
        var sql = string.Join("\n", commands.Select(command => command.CommandText));

        // Assert
        Assert.Contains("DROP INDEX IF EXISTS \"IX_Users_Score\"", sql, StringComparison.Ordinal);
        Assert.Contains(
            "CREATE UNIQUE INDEX \"IX_Users_TotalScore\" ON \"Users\" (\"Score\")",
            sql,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_WithRenameIndexOperationTheModelDoesNotDescribe_EmitsACommentOnlyCommand()
    {
        // Arrange
        using var context = new MigrationDbContext();

        var operation = new RenameIndexOperation
        {
            Table = "Users",
            Name = "IX_Users_Score",
            NewName = "IX_Users_TotalScore",
        };

        // Act
        var sql = Generate(context, operation);

        // Assert
        Assert.Contains("cannot rename index", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CREATE ", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("DROP INDEX", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_WithEnsureSchemaOperation_EmitsACommentOnlyNoOp()
    {
        // Arrange
        using var context = new MigrationDbContext();

        var operation = new EnsureSchemaOperation { Name = "sales" };

        // Act
        var sql = Generate(context, operation);

        // Assert
        Assert.StartsWith("-- ", sql.TrimStart(), StringComparison.Ordinal);
        Assert.Contains("sales", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("CREATE SCHEMA", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Generate_WithUpdateDataOperation_EmitsOneUpdatePerKeyRow()
    {
        // Arrange
        using var context = new MigrationDbContext();

        var operation = new UpdateDataOperation
        {
            Table = "Users",
            KeyColumns = ["Id"],
            KeyValues = new object[,] { { 1 }, { 2 } },
            Columns = ["Score"],
            Values = new object[,] { { 42 }, { 43 } },
        };

        // Act
        var commands = CreateGenerator(context).Generate([operation], context.Model);

        // Assert
        Assert.Equal(2, commands.Count);
        Assert.Contains(
            "UPDATE \"Users\" SET \"Score\" = 42 WHERE \"Id\" = 1",
            commands[0].CommandText,
            StringComparison.Ordinal);
        Assert.Contains(
            "UPDATE \"Users\" SET \"Score\" = 43 WHERE \"Id\" = 2",
            commands[1].CommandText,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_WithUpdateDataOperationOnACompositeKey_JoinsTheKeyPartsWithAnd()
    {
        // Arrange
        using var context = new MigrationDbContext();

        var operation = new UpdateDataOperation
        {
            Table = "Users",
            KeyColumns = ["Id", "Version"],
            KeyValues = new object[,] { { 1, 7 } },
            Columns = ["Score", "Version"],
            Values = new object[,] { { 99, 8 } },
        };

        // Act
        var sql = Generate(context, operation);

        // Assert
        Assert.Contains(
            "UPDATE \"Users\" SET \"Score\" = 99, \"Version\" = 8 WHERE \"Id\" = 1 AND \"Version\" = 7",
            sql,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_WithUpdateDataOperationAndANullKeyPart_UsesIsNull()
    {
        // Arrange
        using var context = new MigrationDbContext();

        var operation = new UpdateDataOperation
        {
            Table = "Users",
            KeyColumns = ["Score"],
            KeyValues = new object[,] { { null! } },
            Columns = ["Version"],
            Values = new object[,] { { 3 } },
        };

        // Act
        var sql = Generate(context, operation);

        // Assert
        Assert.Contains("WHERE \"Score\" IS NULL", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_WithSqlOperation_PassesTheSqlThrough()
    {
        // Arrange
        using var context = new MigrationDbContext();

        var operation = new SqlOperation { Sql = "UPDATE \"Users\" SET \"Score\" = 1 WHERE \"Id\" = 1" };

        // Act
        var sql = Generate(context, operation);

        // Assert
        Assert.Contains(operation.Sql, sql, StringComparison.Ordinal);
        Assert.EndsWith(";", sql.TrimEnd(), StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_WithAForeignKeyMigrationSequence_EmitsSqlWithoutThrowing()
    {
        // Arrange
        using var context = new MigrationDbContext();

        var operations = new MigrationOperation[]
        {
            new CreateTableOperation
            {
                Name = "Blogs",
                Columns =
                {
                    new AddColumnOperation
                    {
                        Table = "Blogs",
                        Name = "Id",
                        ClrType = typeof(int),
                        ColumnType = "INTEGER",
                        IsNullable = false,
                    },
                },
                PrimaryKey = new AddPrimaryKeyOperation { Table = "Blogs", Columns = ["Id"] },
            },
            new CreateTableOperation
            {
                Name = "Posts",
                Columns =
                {
                    new AddColumnOperation
                    {
                        Table = "Posts",
                        Name = "Id",
                        ClrType = typeof(int),
                        ColumnType = "INTEGER",
                        IsNullable = false,
                    },
                    new AddColumnOperation
                    {
                        Table = "Posts",
                        Name = "BlogId",
                        ClrType = typeof(int),
                        ColumnType = "INTEGER",
                        IsNullable = false,
                    },
                },
                PrimaryKey = new AddPrimaryKeyOperation { Table = "Posts", Columns = ["Id"] },
            },
            new AddForeignKeyOperation
            {
                Name = "FK_Posts_Blogs_BlogId",
                Table = "Posts",
                PrincipalTable = "Blogs",
                Columns = ["BlogId"],
                PrincipalColumns = ["Id"],
                OnDelete = ReferentialAction.Cascade,
            },
            new DropForeignKeyOperation { Name = "FK_Posts_Blogs_BlogId", Table = "Posts" },
        };

        // Act
        var sql = Generate(context, operations);

        // Assert
        Assert.Contains("CREATE TABLE \"Posts\"", sql, StringComparison.Ordinal);
        Assert.Contains(
            "ALTER TABLE \"Posts\" ADD CONSTRAINT \"FK_Posts_Blogs_BlogId\" FOREIGN KEY (\"BlogId\") " +
            "REFERENCES \"Blogs\" (\"Id\") ON DELETE CASCADE",
            sql,
            StringComparison.Ordinal);
        Assert.Contains(
            "ALTER TABLE \"Posts\" DROP CONSTRAINT \"FK_Posts_Blogs_BlogId\"",
            sql,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_WithAConstrainedAndAnExcludedForeignKey_EmitsOnlyTheConstrainedForeignKey()
    {
        // Arrange
        using var related = new RelatedDbContext();
        using var excluded = new ExcludedForeignKeyDbContext();

        var excludedForeignKey = excluded
            .GetService<IDesignTimeModel>()
            .Model
            .FindEntityType(typeof(PostRow))!
            .GetForeignKeys()
            .Single();

        // Act
        var relatedScript = GenerateCreateScript(related);
        var excludedScript = GenerateCreateScript(excluded);

        // Assert
        Assert.True(excludedForeignKey.IsExcludedFromMigrations());
        Assert.Contains("FOREIGN KEY", relatedScript, StringComparison.Ordinal);
        Assert.DoesNotContain("FOREIGN KEY", excludedScript, StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_WithANonConstrainedForeignKey_EmitsNoForeignKeyConstraint()
    {
        // Arrange
        using var nonConstrained = new NonConstrainedForeignKeyDbContext();

        var foreignKey = nonConstrained
            .GetService<IDesignTimeModel>()
            .Model
            .FindEntityType(typeof(PostRow))!
            .GetForeignKeys()
            .Single();

        // Act
        var script = GenerateCreateScript(nonConstrained);

        // Assert
        Assert.False(foreignKey.IsConstrained);
        Assert.Contains("CREATE TABLE \"Posts\"", script, StringComparison.Ordinal);
        Assert.DoesNotContain("FOREIGN KEY", script, StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_WithAVectorIndexModel_EmitsCreateVectorIndex()
    {
        // Arrange
        using var context = new VectorDbContext();

        // Act
        var script = GenerateCreateScript(context);

        // Assert
        Assert.Contains(
            "CREATE VECTOR INDEX \"IX_VectorRows_Embedding\" ON \"VectorRows\"(\"Embedding\") USING HNSW",
            script,
            StringComparison.Ordinal);
        Assert.DoesNotContain("CREATE INDEX", script, StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_WithAVectorIndexCreateIndexOperation_EmitsCreateVectorIndex()
    {
        // Arrange
        using var context = new MigrationDbContext();
        var operation = new CreateIndexOperation
        {
            Name = "IX_Docs_Embedding",
            Table = "Docs",
            Columns = ["Embedding"],
        };
        operation.AddAnnotation(SharpCoreDBVectorIndexExtensions.VectorIndexAlgorithmAnnotation, "DISKANN");

        // Act
        var sql = Generate(context, operation);

        // Assert
        Assert.Contains(
            "CREATE VECTOR INDEX \"IX_Docs_Embedding\" ON \"Docs\"(\"Embedding\") USING DISKANN",
            sql,
            StringComparison.Ordinal);
        Assert.DoesNotContain("CREATE INDEX", sql, StringComparison.Ordinal);
    }

    /// <summary>
    /// Issue #1035: a model whose vector index is named explicitly, so a <c>RenameIndexOperation</c> can be pointed at
    /// the target model's index the way EF scaffolds one.
    /// </summary>
    private sealed class NamedVectorIndexDbContext : DbContext
    {
        public DbSet<VectorRow> VectorRows => Set<VectorRow>();

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            optionsBuilder
                .UseSharpCoreDB("Data Source=ef_migrations_vector_rename_test.db;Password=TestPassword123")
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<VectorRow>(b =>
            {
                b.HasKey(row => row.Id);
                b.HasIndex(row => row.Embedding)
                    .HasDatabaseName("IX_VectorRows_Embedding_Renamed")
                    .HasAnnotation(SharpCoreDBVectorIndexExtensions.VectorIndexAlgorithmAnnotation, "FLAT");
            });
        }
    }

    [Fact]
    public void Generate_WithARenamedVectorIndex_RecreatesItAsAVectorIndex()
    {
        // Arrange
        using var context = new NamedVectorIndexDbContext();

        var operation = new RenameIndexOperation
        {
            Table = "VectorRows",
            Name = "IX_VectorRows_Embedding",
            NewName = "IX_VectorRows_Embedding_Renamed",
        };

        // Act
        var sql = Generate(context, operation);

        // Assert
        Assert.Contains("DROP INDEX IF EXISTS \"IX_VectorRows_Embedding\"", sql, StringComparison.Ordinal);
        Assert.Contains(
            "CREATE VECTOR INDEX \"IX_VectorRows_Embedding_Renamed\" ON \"VectorRows\"(\"Embedding\") USING FLAT",
            sql,
            StringComparison.Ordinal);
        Assert.DoesNotContain("CREATE INDEX", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_WithAVectorIndexOverTwoColumns_IsRefusedByName()
    {
        // Arrange
        using var context = new MigrationDbContext();
        var operation = new CreateIndexOperation
        {
            Name = "IX_Docs_Embedding",
            Table = "Docs",
            Columns = ["Embedding", "Title"],
        };
        operation.AddAnnotation(SharpCoreDBVectorIndexExtensions.VectorIndexAlgorithmAnnotation, "HNSW");

        // Act
        var error = Assert.Throws<InvalidOperationException>(
            () => Generate(context, operation));

        // Assert
        Assert.Contains("CREATE VECTOR INDEX takes exactly one VECTOR column", error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The DDL of a model's own tables: the operations EF's model differ derives from it, run through the generator.
    /// </summary>
    private static string GenerateCreateScript(DbContext context)
    {
        var designTimeModel = context.GetService<IDesignTimeModel>().Model;
        var operations = context
            .GetService<IMigrationsModelDiffer>()
            .GetDifferences(null, designTimeModel.GetRelationalModel());

        return string.Join(
            "\n",
            CreateGenerator(context)
                .Generate(operations, designTimeModel)
                .Select(command => command.CommandText));
    }

    private static IMigrationsSqlGenerator CreateGenerator(DbContext context)
        => context.GetService<IMigrationsSqlGenerator>();

    private static string Generate(DbContext context, params MigrationOperation[] operations)
        => string.Join(
            "\n",
            CreateGenerator(context)
                .Generate(operations, context.Model)
                .Select(command => command.CommandText));
}


