// <copyright file="SqlParser.Triggers.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// SqlParser partial class for trigger DDL operations:
/// CREATE TRIGGER, DROP TRIGGER.
///
/// Syntax:
/// CREATE TRIGGER name BEFORE|AFTER INSERT|UPDATE|DELETE ON table
/// BEGIN
///     ... body ...
/// END
/// </summary>
public partial class SqlParser
{
    /// <summary>
    /// The trigger definitions of this database, keyed by name. Each database has its own parser (directory mode keeps
    /// one shared parser per <see cref="Database"/>; single-file mode one per open file), so a trigger belongs to the
    /// schema that declared it: it fires on that database's DML only, and <c>information_schema.triggers</c> and
    /// <c>sqlite_master</c> report only that database's triggers. The registry used to be <em>static</em>
    /// (process-wide), so every database in the process saw — and fired — every other database's triggers (issue #785).
    /// </summary>
    private readonly Dictionary<string, TriggerDefinition> _triggers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _triggerLock = new();

    /// <summary>
    /// Executes CREATE TRIGGER statement.
    /// Syntax: CREATE TRIGGER [IF NOT EXISTS] name BEFORE|AFTER INSERT|UPDATE|DELETE ON table BEGIN ... END
    /// </summary>
    private void ExecuteCreateTrigger(string sql, string[] parts, IWAL? wal)
    {
        if (isReadOnly)
            throw new ReadOnlyDatabaseException("Cannot create trigger in readonly mode");

        // Keywords and identifiers are read from the statement text: a quoted trigger or table name ("tr one",
        // "t 2") is one token and names the same object the bare spelling does (issue #778).
        var text = sql.AsSpan();
        if (!SqlIdentifierScanner.TrySkipKeyword(text, 0, "CREATE", out int cursor)
            || !SqlIdentifierScanner.TrySkipKeyword(text, cursor, "TRIGGER", out cursor))
        {
            throw new ArgumentException("Invalid CREATE TRIGGER syntax");
        }

        var ifNotExists = TrySkipKeywordSequence(text, cursor, ["IF", "NOT", "EXISTS"], out int afterIfNotExists);
        if (ifNotExists)
        {
            cursor = afterIfNotExists;
        }

        if (!TryReadDdlIdentifier(text, cursor, out var triggerName, out cursor))
            throw new ArgumentException("Trigger name is required");

        // Each attempt writes its own result: TrySkipKeyword resets its out parameter to 0 on a miss, so reusing one
        // variable as both the input index and the output would restart the next attempt at 0.
        TriggerTiming timing;
        if (SqlIdentifierScanner.TrySkipKeyword(text, cursor, "BEFORE", out int afterTiming))
            timing = TriggerTiming.Before;
        else if (SqlIdentifierScanner.TrySkipKeyword(text, cursor, "AFTER", out afterTiming))
            timing = TriggerTiming.After;
        else
            throw new ArgumentException("Expected BEFORE or AFTER");

        TriggerEvent triggerEvent;
        if (SqlIdentifierScanner.TrySkipKeyword(text, afterTiming, "INSERT", out int afterEvent))
            triggerEvent = TriggerEvent.Insert;
        else if (SqlIdentifierScanner.TrySkipKeyword(text, afterTiming, "UPDATE", out afterEvent))
            triggerEvent = TriggerEvent.Update;
        else if (SqlIdentifierScanner.TrySkipKeyword(text, afterTiming, "DELETE", out afterEvent))
            triggerEvent = TriggerEvent.Delete;
        else
            throw new ArgumentException("Expected INSERT, UPDATE, or DELETE");

        if (!SqlIdentifierScanner.TrySkipKeyword(text, afterEvent, "ON", out int afterOn)
            || !TryReadDdlIdentifier(text, afterOn, out var tableName, out _))
            throw new ArgumentException("Expected ON keyword");

        // Extract BEGIN...END body
        var beginIdx = sql.IndexOf("BEGIN", StringComparison.OrdinalIgnoreCase);
        var endIdx = sql.LastIndexOf("END", StringComparison.OrdinalIgnoreCase);
        if (beginIdx < 0 || endIdx < 0 || endIdx <= beginIdx)
            throw new ArgumentException("Trigger must have a BEGIN...END block");

        var body = sql[(beginIdx + 5)..endIdx].Trim();

        var trigger = new TriggerDefinition(triggerName, tableName, timing, triggerEvent, body);
        lock (_triggerLock)
        {
            if (ifNotExists && _triggers.ContainsKey(triggerName))
            {
                return;
            }

            _triggers[triggerName] = trigger;
        }
    }

    /// <summary>
    /// Executes DROP TRIGGER statement with optional IF EXISTS clause.
    /// Syntax: DROP TRIGGER [IF EXISTS] trigger_name
    /// </summary>
    private void ExecuteDropTrigger(string sql, string[] parts, IWAL? wal)
    {
        if (isReadOnly)
            throw new ReadOnlyDatabaseException("Cannot drop trigger in readonly mode");

        // Read from the statement text, like DROP TABLE: "tr", [tr], `tr` and a quoted name with a space resolve the
        // same trigger the (bare) definition is keyed by (issue #778).
        if (!TryReadDdlObjectName(sql, ["DROP", "TRIGGER"], ["IF", "EXISTS"], out var name, out bool ifExists))
            throw new ArgumentException("Trigger name is required");

        lock (_triggerLock)
        {
            if (!_triggers.Remove(name))
            {
                if (!ifExists)
                    throw new InvalidOperationException($"Trigger '{name}' does not exist");
                // IF EXISTS: silently skip if trigger doesn't exist
            }
        }
        
        wal?.Log(sql);
    }

    /// <summary>
    /// Fires all matching triggers for a given table and event.
    /// Called from INSERT/UPDATE/DELETE handlers.
    /// </summary>
    /// <param name="tableName">The table being modified.</param>
    /// <param name="timing">BEFORE or AFTER the operation.</param>
    /// <param name="triggerEvent">INSERT, UPDATE, or DELETE.</param>
    /// <param name="newRow">NEW row values (null for DELETE).</param>
    /// <param name="oldRow">OLD row values (null for INSERT).</param>
    internal void FireTriggers(string tableName, TriggerTiming timing, TriggerEvent triggerEvent,
        Dictionary<string, object>? newRow = null, Dictionary<string, object>? oldRow = null)
    {
        // Fast path: no triggers are registered at all (the overwhelming majority of databases).
        // FireTriggers runs twice per INSERT/UPDATE/DELETE, and the LINQ projection below allocates a
        // list even when it matches nothing — so the count check happens before the lock and the
        // projection, not after.
        if (_triggers.Count == 0)
        {
            return;
        }

        List<TriggerDefinition> matching;
        lock (_triggerLock)
        {
            matching = _triggers.Values
                .Where(t => t.TableName.Equals(tableName, StringComparison.OrdinalIgnoreCase)
                         && t.Timing == timing
                         && t.Event == triggerEvent)
                .ToList();
        }

        foreach (var trigger in matching)
        {
            var body = trigger.Body;

            // Substitute NEW.col and OLD.col references
            if (newRow is not null)
            {
                foreach (var (col, val) in newRow)
                {
                    body = body.Replace($"NEW.{col}", val?.ToString() ?? "NULL", StringComparison.OrdinalIgnoreCase);
                }
            }

            if (oldRow is not null)
            {
                foreach (var (col, val) in oldRow)
                {
                    body = body.Replace($"OLD.{col}", val?.ToString() ?? "NULL", StringComparison.OrdinalIgnoreCase);
                }
            }

            // Execute each statement in the trigger body
            var statements = body.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var stmt in statements)
            {
                if (string.IsNullOrWhiteSpace(stmt))
                    continue;

                var stmtParts = stmt.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                ExecuteInternal(stmt.Trim(), stmtParts);
            }
        }
    }

    /// <summary>
    /// True when at least one registered trigger could fire for the given table and event.
    /// <para>
    /// Used by the SQL multi-row INSERT fast path to stay off tables where per-row trigger semantics
    /// matter: a BEFORE INSERT trigger can rewrite the row being inserted, and an AFTER INSERT trigger has
    /// to observe it, so the rows cannot be handed to the batched core in one call.
    /// </para>
    /// </summary>
    internal bool HasTriggersFor(string tableName, TriggerEvent triggerEvent)
    {
        if (_triggers.Count == 0)
        {
            return false;
        }

        lock (_triggerLock)
        {
            foreach (var trigger in _triggers.Values)
            {
                if (trigger.Event == triggerEvent
                    && trigger.TableName.Equals(tableName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Gets all registered trigger names.
    /// </summary>
    public IReadOnlyList<string> GetTriggerNames()
    {
        lock (_triggerLock)
        {
            return [.. _triggers.Keys];
        }
    }

    /// <summary>
    /// The trigger definitions of this database, in name order: what the catalog persistence records
    /// (<see cref="CatalogSnapshot.Capture"/>) and what <c>information_schema.triggers</c> reports.
    /// </summary>
    /// <returns>The registered trigger definitions.</returns>
    internal IReadOnlyList<TriggerDefinition> GetRegisteredTriggers()
    {
        lock (_triggerLock)
        {
            return [.. _triggers.Values.OrderBy(static definition => definition.Name, StringComparer.OrdinalIgnoreCase)];
        }
    }

    /// <summary>
    /// Registers a trigger restored from a persisted catalog. Registration is not DDL, so a read-only database
    /// restores its triggers too — as it restores its views and stored procedures.
    /// </summary>
    /// <param name="name">The trigger name.</param>
    /// <param name="tableName">The table the trigger is attached to.</param>
    /// <param name="timing">BEFORE or AFTER.</param>
    /// <param name="triggerEvent">INSERT, UPDATE or DELETE.</param>
    /// <param name="body">The SQL body between BEGIN and END.</param>
    internal void RegisterPersistedTrigger(string name, string tableName, TriggerTiming timing, TriggerEvent triggerEvent, string body)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        lock (_triggerLock)
        {
            _triggers[name] = new TriggerDefinition(name, tableName, timing, triggerEvent, body ?? string.Empty);
        }
    }

    /// <summary>
    /// Gets all triggers for a specific table.
    /// </summary>
    public IReadOnlyList<TriggerDefinition> GetTriggersForTable(string tableName)
    {
        lock (_triggerLock)
        {
            return _triggers.Values
                .Where(t => t.TableName.Equals(tableName, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
    }
}

/// <summary>
/// When the trigger fires relative to the operation.
/// </summary>
public enum TriggerTiming
{
    /// <summary>Fires before the operation.</summary>
    Before,

    /// <summary>Fires after the operation.</summary>
    After
}

/// <summary>
/// The DML event that fires the trigger.
/// </summary>
public enum TriggerEvent
{
    /// <summary>Fires on INSERT.</summary>
    Insert,

    /// <summary>Fires on UPDATE.</summary>
    Update,

    /// <summary>Fires on DELETE.</summary>
    Delete
}

/// <summary>
/// In-memory definition of a database trigger.
/// </summary>
/// <param name="Name">Trigger name.</param>
/// <param name="TableName">Table the trigger is attached to.</param>
/// <param name="Timing">BEFORE or AFTER.</param>
/// <param name="Event">INSERT, UPDATE, or DELETE.</param>
/// <param name="Body">SQL body between BEGIN...END.</param>
public sealed record TriggerDefinition(string Name, string TableName, TriggerTiming Timing, TriggerEvent Event, string Body);
