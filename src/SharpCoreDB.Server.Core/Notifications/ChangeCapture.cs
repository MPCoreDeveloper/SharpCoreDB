// <copyright file="ChangeCapture.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Server.Core.Notifications;

using SharpCoreDB.Interfaces;

/// <summary>Captured before/after state for one write statement.</summary>
internal sealed class ChangeCaptureContext
{
    public required ParsedChangeStatement Statement { get; init; }
    public IReadOnlyList<Dictionary<string, object>> BeforeRows { get; init; } = [];
    public string? PrimaryKeyColumn { get; init; }
    public List<string>? SchemaColumns { get; init; }
}

/// <summary>
/// Captures row changes for the server write paths. Only runs when the optional change notification service is enabled;
/// pending changes are buffered on the session and published by the transaction commit path.</summary>
internal static class ChangeCapture
{
    public static ChangeCaptureContext? Prepare(
        ClientSession session,
        IDatabase database,
        string sql,
        Dictionary<string, object?>? parameters)
    {
        if (!session.DatabaseInstance.Changes.Enabled)
        {
            return null;
        }

        try
        {
            var statement = ChangeSqlInspector.Parse(sql, parameters);
            if (statement.Kind == ChangeStatementKind.None || string.IsNullOrWhiteSpace(statement.Table))
            {
                return null;
            }

            var schema = database.GetColumns(statement.Table);
            var pkColumn = schema.FirstOrDefault(column => column.IsPrimaryKey)?.Name
                ?? schema.FirstOrDefault()?.Name;
            var before = statement.Kind is ChangeStatementKind.Update or ChangeStatementKind.Delete
                ? QueryRows(database, statement.Table, statement.Where, parameters)
                : [];

            return new ChangeCaptureContext
            {
                Statement = statement,
                BeforeRows = before,
                PrimaryKeyColumn = pkColumn,
                SchemaColumns = schema.Select(column => column.Name).ToList(),
            };
        }
        catch
        {
            // Capturing must never fail the caller's write.
            return null;
        }
    }

    public static void Record(
        ClientSession session,
        ChangeCaptureContext? context,
        IDatabase database,
        int rowsAffected)
    {
        if (context is null || rowsAffected <= 0)
        {
            return;
        }

        try
        {
            var changes = BuildChanges(context, database, rowsAffected);
            if (changes.Count == 0)
            {
                return;
            }

            if (session.HasActiveTransaction)
            {
                session.PendingChanges ??= [];
                session.PendingChanges.AddRange(changes);
            }
            else
            {
                session.DatabaseInstance.Changes.PublishCommitted(
                    session.TenantId,
                    changes,
                    session.DatabaseInstance.Notifications);
            }
        }
        catch
        {
            // Capturing must never fail the caller's write.
        }
    }

    public static void PublishPending(ClientSession session)
    {
        var pending = session.PendingChanges;
        session.PendingChanges = null;
        if (pending is not { Count: > 0 })
        {
            return;
        }

        session.DatabaseInstance.Changes.PublishCommitted(
            session.TenantId,
            pending,
            session.DatabaseInstance.Notifications);
    }

    public static void DiscardPending(ClientSession session) => session.PendingChanges = null;

    private static List<CapturedChange> BuildChanges(
        ChangeCaptureContext context,
        IDatabase database,
        int rowsAffected)
    {
        var statement = context.Statement;
        var changes = new List<CapturedChange>();

        switch (statement.Kind)
        {
            case ChangeStatementKind.Insert:
                AddInsertChanges(context, database, rowsAffected, changes);
                break;

            case ChangeStatementKind.Update:
                AddUpdateChanges(context, database, changes);
                break;

            case ChangeStatementKind.Delete:
                foreach (var oldRow in context.BeforeRows)
                {
                    changes.Add(new CapturedChange
                    {
                        Table = statement.Table,
                        Operation = ChangeOperation.Delete,
                        PrimaryKey = ReadPrimaryKey(oldRow, context.PrimaryKeyColumn),
                        OldValues = CopyRow(oldRow),
                    });
                }

                break;

            case ChangeStatementKind.Truncate:
                changes.Add(new CapturedChange
                {
                    Table = statement.Table,
                    Operation = ChangeOperation.Truncate,
                });
                break;

            case ChangeStatementKind.Ddl:
                changes.Add(new CapturedChange
                {
                    Table = statement.Table,
                    Operation = ChangeOperation.Ddl,
                });
                break;
        }

        return changes;
    }

    private static void AddInsertChanges(
        ChangeCaptureContext context,
        IDatabase database,
        int rowsAffected,
        List<CapturedChange> changes)
    {
        var statement = context.Statement;
        var insert = statement.Insert;
        if (insert is not null)
        {
            var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            if (insert.Columns is not null)
            {
                for (var i = 0; i < Math.Min(insert.Columns.Count, insert.Values.Count); i++)
                {
                    row[insert.Columns[i]] = insert.Values[i];
                }
            }
            else if (context.SchemaColumns is not null)
            {
                for (var i = 0; i < Math.Min(context.SchemaColumns.Count, insert.Values.Count); i++)
                {
                    row[context.SchemaColumns[i]] = insert.Values[i];
                }
            }

            var primaryKey = ReadPrimaryKey(row, context.PrimaryKeyColumn);
            if (string.IsNullOrEmpty(primaryKey) && context.PrimaryKeyColumn is not null)
            {
                try
                {
                    primaryKey = database.GetLastInsertRowId().ToString(System.Globalization.CultureInfo.InvariantCulture);
                    row[context.PrimaryKeyColumn] = primaryKey;
                }
                catch
                {
                    // No usable last-insert id.
                }
            }

            changes.Add(new CapturedChange
            {
                Table = statement.Table,
                Operation = ChangeOperation.Insert,
                PrimaryKey = primaryKey,
                NewValues = row,
                ChangedColumns = row.Keys.ToList(),
            });
            return;
        }

        // Fallback for multi-row/unsupported INSERT shapes: still notify the table without row images.
        changes.Add(new CapturedChange
        {
            Table = statement.Table,
            Operation = ChangeOperation.Insert,
        });
    }

    private static void AddUpdateChanges(
        ChangeCaptureContext context,
        IDatabase database,
        List<CapturedChange> changes)
    {
        var statement = context.Statement;
        if (context.BeforeRows.Count == 0)
        {
            return;
        }

        var pkColumn = context.PrimaryKeyColumn;
        foreach (var oldRow in context.BeforeRows)
        {
            var pk = ReadPrimaryKey(oldRow, pkColumn);
            Dictionary<string, object>? newRow = null;
            if (pkColumn is not null && !string.IsNullOrEmpty(pk))
            {
                try
                {
                    newRow = database.ExecuteQuery(
                        $"SELECT * FROM {statement.Table} WHERE {pkColumn} = @__scdb_change_pk",
                        new Dictionary<string, object?> { ["@__scdb_change_pk"] = pk })
                        .FirstOrDefault();
                }
                catch
                {
                    // Leave the new image unknown rather than failing the write.
                }
            }

            var changed = statement.ChangedColumns;
            if (changed is null or { Count: 0 })
            {
                changed = newRow is null
                    ? null
                    : oldRow.Keys.Where(key => !newRow.TryGetValue(key, out var newValue) ||
                                               !Equals(oldRow[key], newValue)).ToList();
            }

            changes.Add(new CapturedChange
            {
                Table = statement.Table,
                Operation = ChangeOperation.Update,
                PrimaryKey = pk,
                OldValues = CopyRow(oldRow),
                NewValues = newRow is null ? null : CopyRow(newRow),
                ChangedColumns = changed,
            });
        }
    }

    private static List<Dictionary<string, object>> QueryRows(
        IDatabase database,
        string table,
        string? where,
        Dictionary<string, object?>? parameters)
    {
        var sql = string.IsNullOrWhiteSpace(where)
            ? $"SELECT * FROM {table}"
            : $"SELECT * FROM {table} WHERE {where}";
        return database.ExecuteQuery(sql, parameters ?? new Dictionary<string, object?>());
    }

    private static string? ReadPrimaryKey(Dictionary<string, object> row, string? pkColumn)
    {
        if (pkColumn is null)
        {
            return null;
        }

        if (row.TryGetValue(pkColumn, out var value) && value is not null and not DBNull)
        {
            return Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
        }

        return null;
    }

    private static string? ReadPrimaryKey(IReadOnlyDictionary<string, object?> row, string? pkColumn)
    {
        if (pkColumn is null)
        {
            return null;
        }

        if (row.TryGetValue(pkColumn, out var value) && value is not null && value is not DBNull)
        {
            return Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
        }

        return null;
    }

    private static IReadOnlyDictionary<string, object?> CopyRow(IReadOnlyDictionary<string, object> row)
    {
        var copy = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in row)
        {
            copy[key] = value;
        }

        return copy;
    }

    private static IReadOnlyDictionary<string, object?> CopyRow(Dictionary<string, object> row) =>
        CopyRow((IReadOnlyDictionary<string, object>)row);
}
