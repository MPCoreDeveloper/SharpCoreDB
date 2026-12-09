// <copyright file="ConstraintPersistenceTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Schema;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// A CHECK constraint is part of a table's schema, so it must survive the reopen a client's metadata route performs
/// on every call — and it must still be <b>enforced</b> afterwards.
/// <para>
/// Up to 2.3.7 neither layout persisted it: <c>TableMetadataDto</c> had no field for
/// <c>ColumnCheckExpressions</c>/<c>TableCheckConstraints</c> (directory storage) and the single-file column entry
/// wrote its reserved <c>CheckLength</c> tail as zero while no table-level slot existed at all. The same session saw
/// the constraint, a reopened handle reported every other constraint but the CHECK, and a reopened database
/// <b>accepted rows SQLite would reject</b> because the deserialized lists were padded with nulls.
/// </para>
/// <para>
/// The cases below reopen through <see cref="DatabaseFactory"/> — a second handle on the same path, which is the
/// shape the studio uses — and assert through the metadata contract plus enforcement, on directory, page-based and
/// single-file storage.
/// </para>
/// </summary>
public sealed class ConstraintPersistenceTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_CheckPersist_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    public ConstraintPersistenceTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public static TheoryData<string> Modes => new() { "directory", "page-based", "single-file" };

    public void Dispose()
    {
        foreach (var db in this._opened)
        {
            try
            {
                (db as IDisposable)?.Dispose();
            }
            catch (Exception)
            {
                // A database that is already closed is not a test failure.
            }
        }

        try
        {
            if (Directory.Exists(this._root))
            {
                Directory.Delete(this._root, true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of a temp directory.
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Reopen_TableWithColumnAndTableChecks_ReportsBothThroughTheMetadataContract(string mode)
    {
        var path = Path.Combine(this._root, "checks_" + mode);
        CreateAndClose(mode, path);

        var reopened = Open(mode, path);
        var checks = ((IMetadataProvider)reopened).GetConstraints("accounts")
            .Where(constraint => constraint.Kind == ConstraintKind.Check)
            .ToList();

        Assert.Equal(2, checks.Count);
        // A column-level check is stored as the text between its parentheses; a table-level one is stored as written,
        // with the keyword — the same text in both storage layouts, and what the DDL generator normalizes.
        Assert.Contains(checks, check => check.Expression == "balance >= 0");
        Assert.Contains(checks, check => check.Expression == "CHECK (lo <= hi)");
        Assert.Contains(checks, check => check.Name == "CHECK:accounts:balance");
        Assert.Contains(checks, check => check.Name == "CHECK:accounts:1");
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Reopen_InsertViolatingAColumnCheck_IsRejected(string mode)
    {
        var path = Path.Combine(this._root, "colcheck_" + mode);
        CreateAndClose(mode, path);

        var reopened = Open(mode, path);

        reopened.ExecuteSQL("INSERT INTO accounts (id, balance, lo, hi) VALUES (2, 5, 1, 2)");
        Assert.ThrowsAny<Exception>(() =>
            reopened.ExecuteSQL("INSERT INTO accounts (id, balance, lo, hi) VALUES (3, -1, 1, 2)"));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Reopen_InsertViolatingATableCheck_IsRejected(string mode)
    {
        var path = Path.Combine(this._root, "tabcheck_" + mode);
        CreateAndClose(mode, path);

        var reopened = Open(mode, path);

        reopened.ExecuteSQL("INSERT INTO accounts (id, balance, lo, hi) VALUES (2, 5, 1, 2)");
        Assert.ThrowsAny<Exception>(() =>
            reopened.ExecuteSQL("INSERT INTO accounts (id, balance, lo, hi) VALUES (3, 5, 3, 2)"));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Reopen_UpdateViolatingACheck_IsRejected(string mode)
    {
        var path = Path.Combine(this._root, "updatecheck_" + mode);
        CreateAndClose(mode, path);

        var reopened = Open(mode, path);

        reopened.ExecuteSQL("INSERT INTO accounts (id, balance, lo, hi) VALUES (2, 5, 1, 2)");
        Assert.ThrowsAny<Exception>(() => reopened.ExecuteSQL("UPDATE accounts SET balance = -5 WHERE id = 2"));

        // The rejected statement wrote nothing, as SQLite's statement atomicity requires.
        var row = Assert.Single(reopened.ExecuteQuery("SELECT balance FROM accounts WHERE id = 2"));
        Assert.Equal(5L, Convert.ToInt64(row["balance"]));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Reopen_GetCreateTableScript_EmitsBothChecks(string mode)
    {
        var path = Path.Combine(this._root, "script_" + mode);
        CreateAndClose(mode, path);

        var reopened = Open(mode, path);
        var script = ((IMetadataProvider)reopened).GetCreateTableScript("accounts");

        Assert.NotNull(script);
        Assert.Contains("CHECK (balance >= 0)", script, StringComparison.Ordinal);
        Assert.Contains("CHECK (lo <= hi)", script, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Reopen_InformationSchemaTableConstraints_ListsTheChecks(string mode)
    {
        var path = Path.Combine(this._root, "infoschema_" + mode);
        CreateAndClose(mode, path);

        var reopened = Open(mode, path);
        var rows = reopened.ExecuteQuery(
            "SELECT constraint_name, constraint_type FROM information_schema.table_constraints WHERE table_name = 'accounts'");

        Assert.Contains(rows, row => (string)row["constraint_type"] == "CHECK");
        Assert.Contains(rows, row => (string)row["constraint_name"] == "CHECK:accounts:balance");
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void AlterTableAddColumn_ThenReopen_KeepsTheChecks(string mode)
    {
        var path = Path.Combine(this._root, "alter_" + mode);
        CreateAndClose(mode, path);

        var altered = Open(mode, path);
        altered.ExecuteSQL("ALTER TABLE accounts ADD COLUMN note TEXT");
        (altered as IDisposable)?.Dispose();

        var reopened = Open(mode, path);
        var checks = ((IMetadataProvider)reopened).GetConstraints("accounts")
            .Where(constraint => constraint.Kind == ConstraintKind.Check)
            .ToList();

        Assert.Equal(2, checks.Count);
        Assert.ThrowsAny<Exception>(() =>
            reopened.ExecuteSQL("INSERT INTO accounts (id, balance, lo, hi, note) VALUES (4, -1, 1, 2, 'x')"));
    }

    private void CreateAndClose(string mode, string path)
    {
        var db = Open(mode, path);
        var ddl = "CREATE TABLE accounts (id INTEGER PRIMARY KEY, balance INTEGER CHECK (balance >= 0), lo INTEGER, hi INTEGER, CHECK (lo <= hi))";
        db.ExecuteSQL(mode == "page-based" ? ddl + " STORAGE = PAGE_BASED" : ddl);
        db.ExecuteSQL("INSERT INTO accounts (id, balance, lo, hi) VALUES (1, 10, 1, 2)");
        db.Flush();
        (db as IDisposable)?.Dispose();
        this._opened.Remove(db);
    }

    private IDatabase Open(string mode, string path)
    {
        var db = mode == "single-file"
            ? _factory.CreateWithOptions(path, "pw", DatabaseOptions.CreateSingleFileDefault())
            : _factory.Create(path, "pw");

        this._opened.Add(db);
        return db;
    }
}
