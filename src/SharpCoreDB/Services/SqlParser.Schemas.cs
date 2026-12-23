// <copyright file="SqlParser.Schemas.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// SqlParser partial for SQL schemas (issue #789, item D11): <c>CREATE SCHEMA</c> and <c>DROP SCHEMA</c>.
/// <para>
/// A schema is a namespace prefix of the table name: a table created as <c>s1.x</c> lives in the catalog under that
/// qualified name (CREATE TABLE, INSERT, SELECT, UPDATE, DELETE and DROP TABLE accept the dotted name), and this
/// registry records which schemas exist — <c>information_schema.schemata</c> lists them and
/// <c>DROP SCHEMA … CASCADE</c> drops the tables under the prefix. The registry persists with the database catalog
/// (<see cref="CatalogSnapshot"/>) on both storage layouts.
/// </para>
/// </summary>
public partial class SqlParser
{
    /// <summary>The schemas every database exposes without a <c>CREATE SCHEMA</c> statement.</summary>
    private static readonly string[] BuiltInSchemas = ["public", "information_schema", "pg_catalog"];

    private readonly HashSet<string> _schemas = new(StringComparer.OrdinalIgnoreCase);

    private readonly Lock _schemaLock = new();

    /// <summary>Executes <c>CREATE SCHEMA [IF NOT EXISTS] name [AUTHORIZATION owner]</c>.</summary>
    /// <param name="sql">The statement text.</param>
    private void ExecuteCreateSchema(string sql)
    {
        if (isReadOnly)
        {
            throw new ReadOnlyDatabaseException("Cannot create schema in readonly mode");
        }

        var tokens = SqlStatementTokenizer.Tokenize(sql);
        int index = 2; // CREATE SCHEMA
        bool ifNotExists = SkipSequenceWords(tokens, ref index, "IF", "NOT", "EXISTS");
        if (index >= tokens.Count)
        {
            throw new ArgumentException("Schema name is required");
        }

        var name = UnquoteIdentifier(tokens[index++]);
        while (index < tokens.Count)
        {
            if (tokens[index].Equals("AUTHORIZATION", StringComparison.OrdinalIgnoreCase) && index + 1 < tokens.Count)
            {
                index += 2; // the owner is metadata only; every schema here is owned by the database
                continue;
            }

            throw new InvalidOperationException(
                $"Unsupported CREATE SCHEMA option: {tokens[index]} (supported: IF NOT EXISTS, AUTHORIZATION).");
        }

        lock (_schemaLock)
        {
            if (BuiltInSchemas.Contains(name, StringComparer.OrdinalIgnoreCase) || _schemas.Contains(name))
            {
                if (ifNotExists)
                {
                    return;
                }

                throw new InvalidOperationException($"Schema '{name}' already exists.");
            }

            _schemas.Add(name);
        }
    }

    /// <summary>Executes <c>DROP SCHEMA [IF EXISTS] name [CASCADE|RESTRICT]</c>.</summary>
    /// <param name="sql">The statement text.</param>
    /// <param name="wal">The write-ahead log, when the caller keeps one.</param>
    private void ExecuteDropSchema(string sql, IWAL? wal)
    {
        if (isReadOnly)
        {
            throw new ReadOnlyDatabaseException("Cannot drop schema in readonly mode");
        }

        var tokens = SqlStatementTokenizer.Tokenize(sql);
        int index = 2; // DROP SCHEMA
        bool ifExists = SkipSequenceWords(tokens, ref index, "IF", "EXISTS");
        if (index >= tokens.Count)
        {
            throw new ArgumentException("Schema name is required");
        }

        var name = UnquoteIdentifier(tokens[index++]);
        bool cascade = ReadDropSchemaCascade(tokens, index);

        if (BuiltInSchemas.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Schema '{name}' is built in and cannot be dropped.");
        }

        // A schema only a table name implies (CREATE TABLE s.x without CREATE SCHEMA s) exists too (issue #874).
        bool implied = GetImpliedSchemas().Contains(name, StringComparer.OrdinalIgnoreCase);
        lock (_schemaLock)
        {
            if (!_schemas.Contains(name) && !implied)
            {
                if (ifExists)
                {
                    return;
                }

                throw new InvalidOperationException($"Schema '{name}' does not exist.");
            }
        }

        // The tables of a schema are the catalog entries whose name carries its prefix.
        List<string> schemaTables = [.. tables.Keys.Where(key =>
            key.StartsWith(name + ".", StringComparison.OrdinalIgnoreCase))];
        if (schemaTables.Count > 0)
        {
            if (!cascade)
            {
                throw new InvalidOperationException(
                    $"Schema '{name}' is not empty ({schemaTables.Count} table(s)); use DROP SCHEMA {name} CASCADE.");
            }

            foreach (var tableName in schemaTables)
            {
                ExecuteDropTable(["DROP", SqlConstants.TABLE, tableName], $"DROP TABLE {tableName}", wal);
            }
        }

        lock (_schemaLock)
        {
            _schemas.Remove(name);
        }
    }

    /// <summary>Reads the <c>CASCADE</c> / <c>RESTRICT</c> options after the schema name of a DROP SCHEMA.</summary>
    /// <param name="tokens">The statement tokens.</param>
    /// <param name="index">The index of the first option.</param>
    /// <returns><see langword="true"/> when <c>CASCADE</c> was given.</returns>
    private static bool ReadDropSchemaCascade(List<string> tokens, int index)
    {
        bool cascade = false;
        foreach (var word in tokens.Skip(index).Select(static token => token.ToUpperInvariant()))
        {
            if (word == "CASCADE")
            {
                cascade = true;
            }
            else if (word != "RESTRICT")
            {
                throw new InvalidOperationException(
                    $"Unsupported DROP SCHEMA option: {word} (supported: IF EXISTS, CASCADE, RESTRICT).");
            }
        }

        return cascade;
    }

    /// <summary>Gets the created schema names, ordered by name, for the catalog capture.</summary>
    /// <returns>The created schemas (the built-in ones are implicit and not listed).</returns>
    internal IReadOnlyList<string> GetRegisteredSchemas()
    {
        lock (_schemaLock)
        {
            return [.. _schemas.OrderBy(static name => name, StringComparer.OrdinalIgnoreCase)];
        }
    }

    /// <summary>
    /// Gets every schema the database exposes (issue #874): the built-in ones first, then the created ones and the
    /// ones only a table or view name implies (<c>CREATE TABLE newschema.t2</c> without <c>CREATE SCHEMA</c>), ordered
    /// by name. <c>information_schema.schemata</c> and <c>IMetadataProvider.GetSchemas</c> both answer this list.
    /// </summary>
    /// <returns>The schema names.</returns>
    internal IReadOnlyList<string> GetSchemaNames()
    {
        List<string> names = [.. BuiltInSchemas];
        names.AddRange(GetRegisteredSchemas().Concat(GetImpliedSchemas())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(name => !BuiltInSchemas.Contains(name, StringComparer.OrdinalIgnoreCase))
            .OrderBy(static name => name, StringComparer.OrdinalIgnoreCase));
        return names;
    }

    /// <summary>
    /// The schemas named by the prefix of a table or view name. A schema-qualified table can be created without
    /// <c>CREATE SCHEMA</c>; its schema exists for as long as one of its objects does, so it is listed, can be
    /// dropped with <c>CASCADE</c>, and is reported the same way after a reopen without a catalog change.
    /// </summary>
    private List<string> GetImpliedSchemas() =>
        [.. tables.Keys.Concat(GetViewNames())
            .Select(DataStructures.QualifiedName.ExplicitSchema)
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Re-registers a schema from persisted catalog metadata (restore, not DDL).</summary>
    /// <param name="name">Schema name.</param>
    internal void RegisterPersistedSchema(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock (_schemaLock)
        {
            _schemas.Add(name);
        }
    }

    /// <summary>Checks whether a schema exists (the built-in schemas always do).</summary>
    /// <param name="name">Schema name.</param>
    /// <returns><see langword="true"/> when the schema exists.</returns>
    public bool SchemaExists(string name)
    {
        lock (_schemaLock)
        {
            if (BuiltInSchemas.Contains(name, StringComparer.OrdinalIgnoreCase) || _schemas.Contains(name))
            {
                return true;
            }
        }

        return GetImpliedSchemas().Contains(name, StringComparer.OrdinalIgnoreCase);
    }
}
