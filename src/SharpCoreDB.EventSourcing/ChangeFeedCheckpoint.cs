// <copyright file="ChangeFeedCheckpoint.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See file LICENSE in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EventSourcing;

using System.Globalization;
using SharpCoreDB.Interfaces;

/// <summary>Checkpoint for one change-feed subscriber scope.</summary>
/// <param name="Scope">Stable subscriber scope identifier (database/table/client).</param>
/// <param name="LastCommitSeq">Last server commit sequence fully appended to the event store.</param>
/// <param name="UpdatedAtUtc">When the checkpoint was saved.</param>
public sealed record ChangeFeedCheckpoint(
    string Scope,
    long LastCommitSeq,
    DateTimeOffset UpdatedAtUtc);

/// <summary>Persists the resume token of a change-feed subscriber adapter.</summary>
public interface IChangeFeedCheckpointStore
{
    /// <summary>Loads a checkpoint by scope.</summary>
    Task<ChangeFeedCheckpoint?> GetAsync(string scope, CancellationToken cancellationToken = default);

    /// <summary>Saves or replaces a checkpoint.</summary>
    Task SaveAsync(ChangeFeedCheckpoint checkpoint, CancellationToken cancellationToken = default);
}

/// <summary>Thread-safe in-memory change-feed checkpoint store.</summary>
public sealed class InMemoryChangeFeedCheckpointStore : IChangeFeedCheckpointStore
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ChangeFeedCheckpoint> _checkpoints = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public Task<ChangeFeedCheckpoint?> GetAsync(string scope, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        return Task.FromResult(_checkpoints.TryGetValue(scope, out var checkpoint) ? checkpoint : null);
    }

    /// <inheritdoc />
    public Task SaveAsync(ChangeFeedCheckpoint checkpoint, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(checkpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(checkpoint.Scope);
        _checkpoints[checkpoint.Scope] = checkpoint;
        return Task.CompletedTask;
    }
}

/// <summary>Persistent change-feed checkpoint store backed by a SharpCoreDB table.</summary>
public sealed class SharpCoreDbChangeFeedCheckpointStore(
    IDatabase database,
    string tableName = "scdb_change_feed_checkpoints") : IChangeFeedCheckpointStore
{
    private readonly IDatabase _database = database ?? throw new ArgumentNullException(nameof(database));
    private readonly string _tableName = ValidateTableName(tableName);
    private readonly Lock _lock = new();

    /// <inheritdoc />
    public Task<ChangeFeedCheckpoint?> GetAsync(string scope, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);

        lock (_lock)
        {
            EnsureSchema();
            var rows = _database.ExecuteQuery(
                $"SELECT scope, last_commit_seq, updated_at_utc FROM {_tableName} WHERE scope = ? LIMIT 1",
                new Dictionary<string, object?> { ["0"] = scope });
            if (rows.Count == 0)
            {
                return Task.FromResult<ChangeFeedCheckpoint?>(null);
            }

            var row = rows[0];
            var loadedScope = GetStringValue(row, "scope");
            var seq = GetLongValue(row, "last_commit_seq");
            var updatedRaw = GetStringValue(row, "updated_at_utc");
            var updated = DateTimeOffset.TryParse(updatedRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : DateTimeOffset.UtcNow;
            return Task.FromResult<ChangeFeedCheckpoint?>(new ChangeFeedCheckpoint(loadedScope, seq, updated));
        }
    }

    /// <inheritdoc />
    public Task SaveAsync(ChangeFeedCheckpoint checkpoint, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(checkpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(checkpoint.Scope);

        lock (_lock)
        {
            EnsureSchema();
            var updatedAt = checkpoint.UpdatedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
            _database.ExecuteBatchSQL(
            [
                $"DELETE FROM {_tableName} WHERE scope = '{EscapeSqlLiteral(checkpoint.Scope)}'",
                $"INSERT INTO {_tableName} (scope, last_commit_seq, updated_at_utc) VALUES ('{EscapeSqlLiteral(checkpoint.Scope)}', {checkpoint.LastCommitSeq}, '{updatedAt}')",
            ]);
            _database.Flush();
            _database.ForceSave();
            return Task.CompletedTask;
        }
    }

    private void EnsureSchema()
    {
        if (!_database.TryGetTable(_tableName, out _))
        {
            _database.ExecuteSQL($"CREATE TABLE {_tableName} (scope TEXT, last_commit_seq LONG, updated_at_utc TEXT)");
            _database.Flush();
            _database.ForceSave();
        }
    }

    private static string ValidateTableName(string tableName)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            throw new ArgumentException("Table name cannot be null or whitespace.", nameof(tableName));
        }

        foreach (var character in tableName)
        {
            if (!char.IsLetterOrDigit(character) && character != '_')
            {
                throw new ArgumentException("Table name can only contain letters, digits, and underscore.", nameof(tableName));
            }
        }

        return tableName;
    }

    private static string EscapeSqlLiteral(string value) => value.Replace("'", "''", StringComparison.Ordinal);

    private static string GetStringValue(Dictionary<string, object> row, string columnName)
    {
        if (!TryGetColumnValue(row, columnName, out var value) || value is null)
        {
            return string.Empty;
        }

        return Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private static long GetLongValue(Dictionary<string, object> row, string columnName)
    {
        if (!TryGetColumnValue(row, columnName, out var value) || value is null)
        {
            return 0;
        }

        return Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private static bool TryGetColumnValue(Dictionary<string, object> row, string columnName, out object? value)
    {
        if (row.TryGetValue(columnName, out var exactValue))
        {
            value = exactValue;
            return true;
        }

        foreach (var pair in row)
        {
            if (string.Equals(pair.Key, columnName, StringComparison.OrdinalIgnoreCase))
            {
                value = pair.Value;
                return true;
            }
        }

        value = null;
        return false;
    }
}
