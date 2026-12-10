// <copyright file="ProcedurePersistenceTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Schema;

using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Stored procedures are catalog objects: they must survive a reopen, and they must belong to exactly one database.
/// <para>
/// Up to 2.3.7 the registry was a <c>static</c> dictionary on <see cref="SharpCoreDB.Services.SqlParser"/>, so a
/// procedure created in one database was executable from every other database in the process — the tenant leak that
/// issue #570 fixed for views, still open for procedures, where an <c>EXEC</c> runs SQL another tenant authored.
/// Persisting the registry per database is what replaces the reason the dictionary was made static in the first place.
/// </para>
/// </summary>
public sealed class ProcedurePersistenceTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_ProcPersist_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    public ProcedurePersistenceTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public static TheoryData<string> Modes => new() { "directory", "single-file" };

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
    public void Reopen_CreatedProcedure_IsStillExecutable(string mode)
    {
        var path = Path.Combine(this._root, "exec_" + mode);
        CreateAndClose(mode, path);

        var reopened = Open(mode, path);
        reopened.ExecuteSQL("EXEC set_salary @emp_id=1, @new_sal=300");

        var row = Assert.Single(reopened.ExecuteQuery("SELECT salary FROM employees WHERE id = 1"));
        Assert.Equal(300L, Convert.ToInt64(row["salary"]));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Reopen_DroppedProcedure_IsGone(string mode)
    {
        var path = Path.Combine(this._root, "drop_" + mode);
        CreateAndClose(mode, path);

        var dropper = Open(mode, path);
        dropper.ExecuteSQL("DROP PROCEDURE set_salary");
        dropper.Flush();
        (dropper as IDisposable)?.Dispose();

        // The drop is a catalog change like any other: a later handle must not resurrect the procedure.
        var reopened = Open(mode, path);
        Assert.ThrowsAny<Exception>(() => reopened.ExecuteSQL("EXEC set_salary @emp_id=1, @new_sal=300"));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Exec_ProcedureCreatedInAnotherDatabase_IsRefused(string mode)
    {
        var first = Open(mode, Path.Combine(this._root, "tenant_a_" + mode));
        CreateSchema(first);
        first.ExecuteSQL("CREATE PROCEDURE touch_all BEGIN UPDATE employees SET salary = 1 END");

        // A second database in the same process must not see the first one's procedure.
        var second = Open(mode, Path.Combine(this._root, "tenant_b_" + mode));
        CreateSchema(second);

        Assert.ThrowsAny<Exception>(() => second.ExecuteSQL("EXEC touch_all"));
    }

    private static void CreateSchema(IDatabase db)
    {
        db.ExecuteSQL("CREATE TABLE employees (id INTEGER PRIMARY KEY, salary INTEGER)");
        db.ExecuteSQL("INSERT INTO employees (id, salary) VALUES (1, 100)");
    }

    private void CreateAndClose(string mode, string path)
    {
        var db = Open(mode, path);
        CreateSchema(db);
        db.ExecuteSQL(
            "CREATE PROCEDURE set_salary @emp_id INTEGER, @new_sal INTEGER BEGIN UPDATE employees SET salary = @new_sal WHERE id = @emp_id END");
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
