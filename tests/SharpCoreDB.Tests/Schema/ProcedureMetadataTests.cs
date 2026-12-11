// <copyright file="ProcedureMetadataTests.cs" company="MPCoreDeveloper">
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
using SharpCoreDB.Services;
using Xunit;

/// <summary>
/// Issue #658: procedures are persisted in the catalogue and re-seeded on reopen, but no client could read them back —
/// the metadata contract had no procedure record, <c>information_schema.routines</c> answered empty by design and the
/// gRPC contract had no procedure field. These cases pin the contract that closes that gap: a public
/// <see cref="ProcedureInfo"/> with name, parameters and body on <b>both</b> layouts, the reopen a studio's per-call
/// metadata handle performs, the empty database, and the additive default interface member.
/// </summary>
public sealed class ProcedureMetadataTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_Proc658_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    public ProcedureMetadataTests()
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
    public void GetProcedures_OnTheCreatingSession_ReportsNameParametersAndBody(string mode)
    {
        var db = Open(mode, Path.Combine(this._root, "creating_" + mode));
        CreateSchema(db);
        CreateProcedure(db);

        var procedure = Assert.Single(((IMetadataProvider)db).GetProcedures());

        Assert.Equal("set_salary", procedure.Name);
        Assert.Equal(new[] { "@emp_id", "@new_sal" }, procedure.Parameters.Select(parameter => parameter.Name));
        Assert.Equal(new[] { "INTEGER", "INTEGER" }, procedure.Parameters.Select(parameter => parameter.TypeName));
        Assert.All(procedure.Parameters, parameter => Assert.Equal(ParameterMode.In, parameter.Mode));
        Assert.Contains("UPDATE employees SET salary = @new_sal", procedure.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void GetProcedures_ReportsAnOutParameterWithItsDeclaredDirection()
    {
        var db = Open("directory", Path.Combine(this._root, "directions"));
        CreateSchema(db);
        db.ExecuteSQL("CREATE PROCEDURE touch @in_id INTEGER, @out_sal INTEGER OUT BEGIN SELECT @in_id END");

        var procedure = Assert.Single(((IMetadataProvider)db).GetProcedures());

        Assert.Equal(ParameterMode.In, procedure.Parameters[0].Mode);
        Assert.Equal(ParameterMode.Out, procedure.Parameters[1].Mode);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void GetProcedures_AfterAReopen_ReportsTheSameProcedures(string mode)
    {
        var path = Path.Combine(this._root, "reopen_" + mode);
        var creator = Open(mode, path);
        CreateSchema(creator);
        CreateProcedure(creator);
        creator.Flush();
        (creator as IDisposable)?.Dispose();
        this._opened.Remove(creator);

        // The shape a studio's per-call metadata handle uses: a brand-new handle that never declared anything.
        var reopened = Open(mode, path);
        var procedure = Assert.Single(((IMetadataProvider)reopened).GetProcedures());

        Assert.Equal("set_salary", procedure.Name);
        Assert.Equal(2, procedure.Parameters.Count);
        Assert.Contains("UPDATE employees", procedure.Body, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void GetProcedures_ForADatabaseWithoutProcedures_IsEmpty(string mode)
    {
        var db = Open(mode, Path.Combine(this._root, "empty_" + mode));
        CreateSchema(db);

        Assert.Empty(((IMetadataProvider)db).GetProcedures());
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void GetProcedures_ForASecondDatabase_DoesNotListTheFirstDatabasesProcedures(string mode)
    {
        var first = Open(mode, Path.Combine(this._root, "tenant_a_" + mode));
        CreateSchema(first);
        CreateProcedure(first);

        var second = Open(mode, Path.Combine(this._root, "tenant_b_" + mode));
        CreateSchema(second);

        Assert.Empty(((IMetadataProvider)second).GetProcedures());
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void InformationSchemaRoutines_ListsTheProcedures(string mode)
    {
        var db = Open(mode, Path.Combine(this._root, "routines_" + mode));
        CreateSchema(db);
        CreateProcedure(db);

        var rows = db.ExecuteQuery(
            "SELECT routine_name, routine_type FROM information_schema.routines ORDER BY routine_name");

        var row = Assert.Single(rows);
        Assert.Equal("set_salary", Convert.ToString(row["routine_name"]));
        Assert.Equal("PROCEDURE", Convert.ToString(row["routine_type"]));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void InformationSchemaRoutines_ForATableOnlyDatabase_AnswersTheSameShapeWithNoRows(string mode)
    {
        var db = Open(mode, Path.Combine(this._root, "routines_empty_" + mode));
        CreateSchema(db);

        Assert.Empty(db.ExecuteQuery("SELECT routine_name, routine_type FROM information_schema.routines"));

        // The view still answers its full column list, so the SQL surface does not change shape.
        var row = Assert.Single(db.ExecuteQuery(
            "SELECT COUNT(*) AS cnt FROM information_schema.routines"));
        Assert.Equal(0L, Convert.ToInt64(row["cnt"]));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void InformationSchemaParameters_ListsTheDeclaredParametersInOrder(string mode)
    {
        var db = Open(mode, Path.Combine(this._root, "parameters_" + mode));
        CreateSchema(db);
        CreateProcedure(db);

        var rows = db.ExecuteQuery(
            "SELECT specific_name, ordinal_position, parameter_name, parameter_mode, data_type "
            + "FROM information_schema.parameters ORDER BY ordinal_position");

        Assert.Equal(new[] { "@emp_id", "@new_sal" }, rows.Select(row => Convert.ToString(row["parameter_name"])));
        Assert.Equal(new[] { 1, 2 }, rows.Select(row => Convert.ToInt32(row["ordinal_position"])));
        Assert.All(rows, row => Assert.Equal("IN", Convert.ToString(row["parameter_mode"])));
        Assert.All(rows, row => Assert.Equal("integer", Convert.ToString(row["data_type"])));
        Assert.All(rows, row => Assert.Equal("set_salary", Convert.ToString(row["specific_name"])));
    }

    [Fact]
    public void GetProcedures_OnAProviderThatPredatesTheMember_ReturnsEmpty()
    {
        // The member is additive: an implementation written before #658 must still compile and answer "none".
        IMetadataProvider legacy = new LegacyMetadataProvider();

        Assert.Empty(legacy.GetProcedures());
        Assert.Empty(legacy.GetViews());
    }

    private static void CreateSchema(IDatabase db)
    {
        db.ExecuteSQL("CREATE TABLE employees (id INTEGER PRIMARY KEY, salary INTEGER)");
        db.ExecuteSQL("INSERT INTO employees (id, salary) VALUES (1, 100)");
    }

    private static void CreateProcedure(IDatabase db) =>
        db.ExecuteSQL(
            "CREATE PROCEDURE set_salary @emp_id INTEGER, @new_sal INTEGER "
            + "BEGIN UPDATE employees SET salary = @new_sal WHERE id = @emp_id END");

    private IDatabase Open(string mode, string path)
    {
        var db = mode == "single-file"
            ? _factory.CreateWithOptions(path, "pw", DatabaseOptions.CreateSingleFileDefault())
            : _factory.Create(path, "pw");

        this._opened.Add(db);
        return db;
    }

    /// <summary>A metadata provider that predates issue #658: it implements nothing beyond the contract.</summary>
    private sealed class LegacyMetadataProvider : IMetadataProvider
    {
    }
}

