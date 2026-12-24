// <copyright file="DialectConstraintNamingTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Schema;

using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// Spec 010, dialect-aware constraint naming (issue #898): the PostgreSQL and T-SQL profiles name an unnamed PRIMARY
/// KEY <c>&lt;table&gt;_pkey</c>, exactly as PostgreSQL names it, while the SQLite profiles keep the deterministic
/// <c>PRIMARY_KEY:&lt;table&gt;</c> marker the engine always used. A declared <c>CONSTRAINT name</c> always wins.
/// Lives in <c>SharpCoreDB.Tests.Schema</c> so the <c>engine-metadata</c> mutation slice (filter
/// <c>FullyQualifiedName~Tests.Schema</c>) covers the naming code in <c>DeclaredConstraintNames</c>,
/// <c>TableConstraints</c>, <c>SqliteSchemaText</c> and <c>TableKeyAlterations</c>.
/// </summary>
public sealed class DialectConstraintNamingTests : IDisposable
{
    private readonly DialectProfileTestHost _host = new("SCDB_CnName", "cnn");

    public void Dispose() => _host.Dispose();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PostgresProfile_UnnamedPrimaryKey_IsNamedTablePkey_AndDrops(bool singleFile)
    {
        var db = _host.Open(SqlDialectKind.Postgres, singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE lines (id INTEGER PRIMARY KEY, v INTEGER)");
            AssertPkNamed(db, "lines", "lines_pkey");

            db.ExecuteSQL("ALTER TABLE lines DROP CONSTRAINT lines_pkey");
            Assert.Empty(PrimaryKeys(db, "lines"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TSqlProfile_UnnamedPrimaryKey_IsNamedTablePkey(bool singleFile)
    {
        var db = _host.Open(SqlDialectKind.TSql, singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE lines (id INTEGER PRIMARY KEY, v INTEGER)");
            AssertPkNamed(db, "lines", "lines_pkey");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SqliteProfiles_UnnamedPrimaryKey_KeepTheDeterministicMarker(bool singleFile)
    {
        foreach (var (dialect, suffix) in new[] { (SqlDialectKind.Native, "native"), (SqlDialectKind.Sqlite, "sqlite") })
        {
            var db = _host.Factory.Create(
                Path.Combine(_host.Root, $"cnn_{suffix}{(singleFile ? ".scdb" : "dir")}"), "pw",
                config: new DatabaseConfig { SqlDialect = dialect });
            try
            {
                db.ExecuteSQL("CREATE TABLE lines (id INTEGER PRIMARY KEY, v INTEGER)");
                AssertPkNamed(db, "lines", "PRIMARY_KEY:lines");
            }
            finally
            {
                (db as IDisposable)?.Dispose();
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PostgresProfile_DeclaredConstraintName_WinsOverTablePkey(bool singleFile)
    {
        var db = _host.Open(SqlDialectKind.Postgres, singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER, CONSTRAINT pk_t PRIMARY KEY (id))");
            AssertPkNamed(db, "t", "pk_t");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PostgresProfile_AddPrimaryKey_NamesItTablePkey(bool singleFile)
    {
        var db = _host.Open(SqlDialectKind.Postgres, singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER, v INTEGER)");
            db.ExecuteSQL("ALTER TABLE t ADD PRIMARY KEY (id)");
            AssertPkNamed(db, "t", "t_pkey");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PostgresProfile_ReopenedTable_KeepsTheTablePkeyName_AndDrops(bool singleFile)
    {
        var path = Path.Combine(_host.Root, singleFile ? "reopen.scdb" : "reopendir");
        var config = new DatabaseConfig { SqlDialect = SqlDialectKind.Postgres };
        var db = _host.Factory.Create(path, "pw", config: config);
        try
        {
            db.ExecuteSQL("CREATE TABLE lines (id INTEGER PRIMARY KEY, v INTEGER)");
            AssertPkNamed(db, "lines", "lines_pkey");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        var reopened = _host.Factory.Create(path, "pw", config: config);
        try
        {
            AssertPkNamed(reopened, "lines", "lines_pkey");

            reopened.ExecuteSQL("ALTER TABLE lines DROP CONSTRAINT lines_pkey");
            Assert.Empty(PrimaryKeys(reopened, "lines"));
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PostgresProfile_CompositeUnnamedPrimaryKey_IsNamedTablePkey_AndDrops(bool singleFile)
    {
        var db = _host.Factory.Create(
            Path.Combine(_host.Root, $"comp{(singleFile ? ".scdb" : "dir")}"), "pw",
            config: new DatabaseConfig { SqlDialect = SqlDialectKind.Postgres });
        try
        {
            db.ExecuteSQL("CREATE TABLE cells (x INTEGER, y INTEGER, v TEXT, PRIMARY KEY (x, y))");
            AssertPkNamed(db, "cells", "cells_pkey");

            db.ExecuteSQL("ALTER TABLE cells DROP CONSTRAINT cells_pkey");
            Assert.Empty(PrimaryKeys(db, "cells"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PostgresProfile_ForeignKey_NamesTheReferencedKeyAsTablePkey(bool singleFile)
    {
        var db = _host.Factory.Create(
            Path.Combine(_host.Root, $"fk{(singleFile ? ".scdb" : "dir")}"), "pw",
            config: new DatabaseConfig { SqlDialect = SqlDialectKind.Postgres });
        try
        {
            db.ExecuteSQL("CREATE TABLE parent (id INTEGER PRIMARY KEY, v INTEGER)");
            db.ExecuteSQL("CREATE TABLE child (id INTEGER PRIMARY KEY, pid INTEGER REFERENCES parent(id))");
            var fk = ((IMetadataProvider)db).GetConstraints("child").Single(static c => c.Kind == ConstraintKind.ForeignKey);
            Assert.Equal("parent_pkey", fk.ReferencedConstraint);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private static List<ConstraintDescriptor> PrimaryKeys(IDatabase db, string tableName) =>
        ((IMetadataProvider)db).GetConstraints(tableName).Where(static c => c.Kind == ConstraintKind.PrimaryKey).ToList();

    private static void AssertPkNamed(IDatabase db, string tableName, string expectedName)
    {
        var keys = PrimaryKeys(db, tableName);
        Assert.Single(keys);
        Assert.Equal(expectedName, keys[0].Name);
    }
}