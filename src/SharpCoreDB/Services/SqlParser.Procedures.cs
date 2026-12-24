// <copyright file="SqlParser.Procedures.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using SharpCoreDB.Constants;
using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// SqlParser partial class for stored procedure DDL operations:
/// CREATE PROCEDURE, DROP PROCEDURE, EXEC.
/// </summary>
public partial class SqlParser
{
    /// <summary>
    /// In-memory registry of stored procedures, keyed by name.
    /// <para>
    /// Per parser, and therefore per database — a database owns exactly one <see cref="SqlParser"/>, so a procedure
    /// created in one database is not executable from another. It used to be a <c>static</c> dictionary "so procedures
    /// survive across SqlParser instances within the same process", which leaked one tenant's procedures into every
    /// other database in server mode: an <c>EXEC</c> ran SQL another tenant had authored. That is the same defect
    /// issue #570 fixed for views, and it is replaced by the opposite mechanism — the registry is persisted with the
    /// database's catalog and re-seeded when the parser is created, so surviving a reopen no longer needs a static.
    /// </para>
    /// </summary>
    private readonly Dictionary<string, StoredProcedureDefinition> _procedures = new(StringComparer.OrdinalIgnoreCase);

    private readonly Lock _procedureLock = new();

    /// <summary>
    /// Executes CREATE PROCEDURE statement.
    /// Syntax: CREATE PROCEDURE name @p1 TYPE [MODE], @p2 TYPE BEGIN ... END
    /// </summary>
    private void ExecuteCreateProcedure(string sql, string[] parts, IWAL? wal)
    {
        if (isReadOnly)
            throw new ReadOnlyDatabaseException("Cannot create procedure in readonly mode");

        // The name is read from the statement text and unquoted, like every other DDL identifier (issue #778).
        var text = sql.AsSpan();
        if (!SqlIdentifierScanner.TrySkipKeyword(text, 0, "CREATE", out int cursor)
            || !SqlIdentifierScanner.TrySkipKeyword(text, cursor, "PROCEDURE", out cursor)
            || !TryReadDdlIdentifier(text, cursor, out var procedureName, out int afterName))
        {
            throw new ArgumentException("Procedure name is required");
        }

        // The body's BEGIN is searched after the name, so a procedure whose name contains "BEGIN" still parses.
        var beginIdx = sql.IndexOf("BEGIN", Math.Min(afterName, sql.Length), StringComparison.OrdinalIgnoreCase);
        var endIdx = sql.LastIndexOf("END", StringComparison.OrdinalIgnoreCase);
        if (beginIdx < 0 || endIdx < 0 || endIdx <= beginIdx)
            throw new ArgumentException("Procedure must have a BEGIN...END block");

        // Parameter text sits between procedure name and BEGIN
        var paramText = sql[afterName..beginIdx].Trim();
        var parameters = ParseProcedureParams(paramText);

        var body = sql[(beginIdx + 5)..endIdx].Trim();

        var proc = new StoredProcedureDefinition(procedureName, parameters, body);
        lock (_procedureLock)
        {
            _procedures[procedureName] = proc;
        }
    }

    /// <summary>
    /// Executes DROP PROCEDURE statement with optional IF EXISTS clause.
    /// Syntax: DROP PROCEDURE [IF EXISTS] procedure_name
    /// </summary>
    private void ExecuteDropProcedure(string sql, string[] parts, IWAL? wal)
    {
        if (isReadOnly)
            throw new ReadOnlyDatabaseException("Cannot drop procedure in readonly mode");

        // Read from the statement text, like DROP TABLE: "p", [p], `p` and a quoted name with a space resolve the
        // same procedure the (bare) definition is keyed by (issue #778).
        if (!TryReadDdlObjectName(sql, ["DROP", "PROCEDURE"], ["IF", "EXISTS"], out var name, out bool ifExists))
            throw new ArgumentException("Procedure name is required");

        lock (_procedureLock)
        {
            if (!_procedures.Remove(name))
            {
                if (!ifExists)
                    throw new InvalidOperationException($"Procedure '{name}' does not exist");
                // IF EXISTS: silently skip if procedure doesn't exist
            }
        }
        
        wal?.Log(sql);
    }

    /// <summary>
    /// Executes EXEC statement by looking up the procedure and running its body.
    /// Syntax: EXEC ProcName @p1=value, @p2=value
    /// </summary>
    private void ExecuteExecProcedure(string sql, string[] parts)
    {
        // The name is read from the statement text and unquoted, so EXEC "p one" finds the procedure
        // CREATE PROCEDURE "p one" registered (issue #778).
        var text = sql.AsSpan();
        if (!SqlIdentifierScanner.TrySkipKeyword(text, 0, "EXEC", out int cursor)
            || !TryReadDdlIdentifier(text, cursor, out var procName, out int afterName))
        {
            throw new ArgumentException("Procedure name is required for EXEC");
        }

        StoredProcedureDefinition proc;
        lock (_procedureLock)
        {
            if (!_procedures.TryGetValue(procName, out proc))
                throw new InvalidOperationException($"Procedure '{procName}' not found");
        }

        // Parse inline arguments: everything after the procedure name
        var argsText = sql[afterName..].Trim().TrimEnd(';');
        var argValues = ParseExecArguments(argsText);

        RunProcedureBody(proc, argValues);
    }

    /// <summary>
    /// Executes a <c>CALL name(arg, ...)</c> statement (issue #901): PostgreSQL's spelling for invoking a procedure.
    /// The positional arguments map onto the declared parameters in declaration order, and the body runs through the
    /// same path as <c>EXEC</c>.
    /// </summary>
    /// <param name="sql">The statement text.</param>
    /// <param name="parts">The statement split on whitespace.</param>
    private void ExecuteCallProcedure(string sql, string[] parts)
    {
        var text = sql.AsSpan();
        if (!SqlIdentifierScanner.TrySkipKeyword(text, 0, "CALL", out int cursor)
            || !TryReadDdlIdentifier(text, cursor, out var procName, out int afterName))
        {
            throw new ArgumentException("Procedure name is required for CALL");
        }

        StoredProcedureDefinition proc;
        lock (_procedureLock)
        {
            if (!_procedures.TryGetValue(procName, out proc))
                throw new InvalidOperationException($"Procedure '{procName}' not found");
        }

        var argValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var rest = sql[afterName..].Trim().TrimEnd(';');
        if (rest.StartsWith('(') && rest.EndsWith(')'))
        {
            var argsText = rest[1..^1].Trim();
            if (argsText.Length > 0)
            {
                var values = argsText.Split(',').Select(static argument => argument.Trim()).ToList();
                if (values.Count > proc.Parameters.Count)
                {
                    throw new ArgumentException(
                        $"CALL '{procName}' takes {proc.Parameters.Count} argument(s), got {values.Count}");
                }

                for (var i = 0; i < values.Count; i++)
                {
                    argValues[proc.Parameters[i].Name] = values[i];
                }
            }
        }
        else if (rest.Length > 0)
        {
            throw new ArgumentException("CALL arguments must be written in parentheses: CALL name(arg, ...)");
        }

        RunProcedureBody(proc, argValues);
    }

    /// <summary>Substitutes the argument values into the body and executes each of its statements.</summary>
    /// <param name="proc">The procedure.</param>
    /// <param name="argValues">The argument values, by parameter name.</param>
    private void RunProcedureBody(StoredProcedureDefinition proc, Dictionary<string, string> argValues)
    {
        // Substitute parameters into the body and execute each statement
        var body = proc.Body;
        foreach (var param in proc.Parameters)
        {
            if (argValues.TryGetValue(param.Name, out var val))
            {
                body = body.Replace(param.Name, val, StringComparison.OrdinalIgnoreCase);
            }
        }

        // Split body on semicolons and execute each statement
        var statements = body.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var stmt in statements)
        {
            if (string.IsNullOrWhiteSpace(stmt))
                continue;

            var stmtParts = stmt.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            ExecuteInternal(stmt.Trim(), stmtParts);
        }
    }

    /// <summary>
    /// Gets all registered procedure names.
    /// </summary>
    public IReadOnlyList<string> GetProcedureNames()
    {
        lock (_procedureLock)
        {
            return [.. _procedures.Keys];
        }
    }

    /// <summary>
    /// Gets a snapshot of the registered procedure definitions, ordered by name, so the catalog can be persisted
    /// without holding the registry lock while it builds the records.
    /// </summary>
    /// <returns>The procedure definitions, ordered by name.</returns>
    internal IReadOnlyList<StoredProcedureDefinition> GetRegisteredProcedures()
    {
        lock (_procedureLock)
        {
            return [.. _procedures.Values.OrderBy(static procedure => procedure.Name, StringComparer.OrdinalIgnoreCase)];
        }
    }

    /// <summary>
    /// Registers a procedure that came from persisted metadata rather than from <c>CREATE PROCEDURE</c>.
    /// Restoring a catalog is not DDL, so this works on a read-only database too.
    /// </summary>
    /// <param name="name">The procedure name.</param>
    /// <param name="parameters">The declared parameters, in declaration order.</param>
    /// <param name="body">The SQL body between <c>BEGIN</c> and <c>END</c>.</param>
    internal void RegisterPersistedProcedure(string name, List<ProcedureParameter> parameters, string body)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(body);

        var procedure = new StoredProcedureDefinition(name, parameters, body);
        lock (_procedureLock)
        {
            _procedures[name] = procedure;
        }
    }

    /// <summary>
    /// Parses procedure parameter definitions.
    /// Format: @p1 TYPE [MODE], @p2 TYPE [MODE]
    /// </summary>
    private static List<ProcedureParameter> ParseProcedureParams(string text)
    {
        List<ProcedureParameter> result = [];
        if (string.IsNullOrWhiteSpace(text))
            return result;

        foreach (var segment in text.Split(','))
        {
            var tokens = segment.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 2)
                continue;

            var name = tokens[0];
            if (!name.StartsWith('@'))
                throw new ArgumentException($"Parameter name must start with @: {name}");

            var mode = ParameterMode.In;
            if (tokens.Length > 2)
            {
                mode = tokens[2].ToUpperInvariant() switch
                {
                    "IN" => ParameterMode.In,
                    "OUT" => ParameterMode.Out,
                    "INOUT" => ParameterMode.InOut,
                    _ => ParameterMode.In
                };
            }

            result.Add(new ProcedureParameter(name, tokens[1], mode));
        }

        return result;
    }

    /// <summary>
    /// Parses EXEC inline arguments: @p1=value, @p2='text'
    /// </summary>
    private static Dictionary<string, string> ParseExecArguments(string text)
    {
        Dictionary<string, string> result = new(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text))
            return result;

        foreach (var segment in text.Split(','))
        {
            var eqIdx = segment.IndexOf('=');
            if (eqIdx < 0)
                continue;

            var paramName = segment[..eqIdx].Trim();
            var paramValue = segment[(eqIdx + 1)..].Trim().TrimEnd(';');
            result[paramName] = paramValue;
        }

        return result;
    }
}

/// <summary>
/// Stored procedure parameter mode.
/// </summary>
public enum ParameterMode
{
    /// <summary>Input parameter (default).</summary>
    In = 0,

    /// <summary>Output parameter.</summary>
    Out = 1,

    /// <summary>Input/output parameter.</summary>
    InOut = 2
}

/// <summary>
/// Parameter definition for a stored procedure.
/// </summary>
/// <param name="Name">Parameter name including @ prefix.</param>
/// <param name="TypeName">SQL type name (INTEGER, TEXT, etc.).</param>
/// <param name="Mode">Parameter direction.</param>
public sealed record ProcedureParameter(string Name, string TypeName, ParameterMode Mode);

/// <summary>
/// In-memory definition of a stored procedure.
/// </summary>
/// <param name="Name">Procedure name.</param>
/// <param name="Parameters">Parameter definitions.</param>
/// <param name="Body">SQL body between BEGIN...END.</param>
public sealed record StoredProcedureDefinition(string Name, List<ProcedureParameter> Parameters, string Body);

