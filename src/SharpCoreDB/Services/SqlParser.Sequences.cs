// <copyright file="SqlParser.Sequences.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

/// <summary>
/// SqlParser partial class for SQL sequence objects: <c>CREATE SEQUENCE</c>, <c>DROP SEQUENCE</c> and the
/// <c>NEXT VALUE FOR name</c> generator expression (issue #789, item D12).
/// <para>
/// The registry is a field of the parser (one parser per database handle), persisted with the database's catalog —
/// the metadata document for directory storage and the <c>sys:catalog</c> block for single-file storage — through
/// <see cref="CatalogSnapshot"/>, so a sequence and its current value survive a reopen on both layouts.
/// </para>
/// </summary>
public partial class SqlParser
{
    /// <summary>In-memory registry of sequence definitions, keyed by name.</summary>
    private readonly Dictionary<string, SequenceDefinition> _sequences = new(StringComparer.OrdinalIgnoreCase);

    private readonly Lock _sequenceLock = new();

    /// <summary>Set when <c>NEXT VALUE FOR</c> advanced a sequence, so the owning database can persist the catalog.</summary>
    private bool _sequenceValueAdvanced;

    private long _lastSequenceValue;

    private bool _hasLastSequenceValue;

    /// <summary>The last value returned by <c>nextval()</c> or <c>setval()</c> in this session, or none yet.</summary>
    internal long? LastSequenceValue => _hasLastSequenceValue ? _lastSequenceValue : null;

    /// <summary>
    /// Reports whether a sequence value advanced since the last call and clears the flag. A <c>NEXT VALUE FOR</c>
    /// changes catalog state, and single-file storage only writes its catalog block on demand — without this the block
    /// kept the value from <c>CREATE SEQUENCE</c> and a reopen restarted the sequence.
    /// </summary>
    /// <returns><see langword="true"/> when a sequence advanced since the previous call.</returns>
    internal bool ConsumeSequenceChange()
    {
        // Fast path for the common statement that touched no sequence: no lock on every query.
        if (!Volatile.Read(ref _sequenceValueAdvanced))
        {
            return false;
        }

        lock (_sequenceLock)
        {
            bool changed = _sequenceValueAdvanced;
            _sequenceValueAdvanced = false;
            return changed;
        }
    }

    /// <summary>Executes <c>CREATE SEQUENCE [IF NOT EXISTS] name [AS type] [START WITH n] [INCREMENT BY n]</c>.</summary>
    /// <param name="sql">The statement text.</param>
    private void ExecuteCreateSequence(string sql)
    {
        if (isReadOnly)
            throw new ReadOnlyDatabaseException("Cannot create sequence in readonly mode");

        var tokens = SqlStatementTokenizer.Tokenize(sql);
        int index = 2; // CREATE SEQUENCE
        bool ifNotExists = SkipSequenceWords(tokens, ref index, "IF", "NOT", "EXISTS");
        if (index >= tokens.Count)
            throw new ArgumentException("Sequence name is required");

        var name = ReadSequenceName(tokens, ref index);
        long startWith = 1;
        long incrementBy = 1;

        while (index < tokens.Count)
        {
            var word = tokens[index].ToUpperInvariant();
            if (word == "AS" && index + 1 < tokens.Count)
            {
                index += 2; // AS <integer type> — every sequence value is a 64-bit integer here
                continue;
            }

            if (word == "START" && NextSequenceWord(tokens, index, "WITH"))
            {
                startWith = ReadSequenceNumber(tokens, index + 2, "START WITH", name);
                index += 3;
                continue;
            }

            if (word == "INCREMENT" && NextSequenceWord(tokens, index, "BY"))
            {
                incrementBy = ReadSequenceNumber(tokens, index + 2, "INCREMENT BY", name);
                if (incrementBy == 0)
                {
                    throw new InvalidOperationException(
                        $"CREATE SEQUENCE '{name}': INCREMENT BY must not be zero.");
                }

                index += 3;
                continue;
            }

            throw new InvalidOperationException(
                $"Unsupported CREATE SEQUENCE option: {tokens[index]} (supported: AS, START WITH, INCREMENT BY).");
        }

        lock (_sequenceLock)
        {
            if (_sequences.ContainsKey(name))
            {
                if (ifNotExists)
                {
                    return;
                }

                throw new InvalidOperationException($"Sequence '{name}' already exists.");
            }

            _sequences[name] = new SequenceDefinition(name, startWith, incrementBy);
        }
    }

    /// <summary>Executes <c>DROP SEQUENCE [IF EXISTS] name [CASCADE|RESTRICT]</c>.</summary>
    /// <param name="sql">The statement text.</param>
    private void ExecuteDropSequence(string sql)
    {
        if (isReadOnly)
            throw new ReadOnlyDatabaseException("Cannot drop sequence in readonly mode");

        var tokens = SqlStatementTokenizer.Tokenize(sql);
        int index = 2; // DROP SEQUENCE
        bool ifExists = SkipSequenceWords(tokens, ref index, "IF", "EXISTS");
        if (index >= tokens.Count)
            throw new ArgumentException("Sequence name is required");

        var name = ReadSequenceName(tokens, ref index);
        if (index < tokens.Count && tokens[index].ToUpperInvariant() is not ("CASCADE" or "RESTRICT"))
        {
            throw new InvalidOperationException($"Unsupported DROP SEQUENCE option: {tokens[index]}.");
        }

        lock (_sequenceLock)
        {
            if (!_sequences.Remove(name) && !ifExists)
            {
                throw new InvalidOperationException($"Sequence '{name}' does not exist.");
            }
        }
    }

    /// <summary>
    /// Advances <paramref name="name"/> and returns its next value — the evaluation of <c>NEXT VALUE FOR name</c>.
    /// </summary>
    /// <param name="name">The sequence name.</param>
    /// <returns>The next value.</returns>
    /// <exception cref="InvalidOperationException">No sequence has that name.</exception>
    internal long NextSequenceValue(string name)
    {
        lock (_sequenceLock)
        {
            if (!_sequences.TryGetValue(name, out var sequence))
            {
                throw new InvalidOperationException($"Sequence '{name}' does not exist.");
            }

            sequence.CurrentValue = sequence.CurrentValue is null
                ? sequence.StartWith
                : sequence.CurrentValue + sequence.IncrementBy;
            _lastSequenceValue = sequence.CurrentValue.Value;
            _hasLastSequenceValue = true;
            _sequenceValueAdvanced = true;
            return sequence.CurrentValue.Value;
        }
    }

    /// <summary>
    /// Returns the current value of <paramref name="name"/> without advancing it — PostgreSQL <c>currval()</c>.
    /// </summary>
    /// <param name="name">The sequence name.</param>
    /// <returns>The last value produced by the sequence in this session.</returns>
    /// <exception cref="InvalidOperationException">No sequence has that name or it has not produced a value yet.</exception>
    internal long CurrentSequenceValue(string name)
    {
        lock (_sequenceLock)
        {
            if (!_sequences.TryGetValue(name, out var sequence))
            {
                throw new InvalidOperationException($"Sequence '{name}' does not exist.");
            }

            if (sequence.CurrentValue is null)
            {
                throw new InvalidOperationException(
                    $"currval of sequence \"{name}\" is not yet defined in this session.");
            }

            return sequence.CurrentValue.Value;
        }
    }

    /// <summary>
    /// Sets the current value of a sequence — PostgreSQL <c>setval(name, value[, is_called])</c>. With
    /// <paramref name="isCalled"/> false the next <c>nextval()</c> returns <paramref name="value"/>.
    /// </summary>
    /// <param name="name">The sequence name.</param>
    /// <param name="value">The value to set.</param>
    /// <param name="isCalled">Whether the value counts as already handed out.</param>
    /// <returns>The supplied value.</returns>
    internal long SetSequenceValue(string name, long value, bool isCalled = true)
    {
        lock (_sequenceLock)
        {
            if (!_sequences.TryGetValue(name, out var sequence))
            {
                throw new InvalidOperationException($"Sequence '{name}' does not exist.");
            }

            sequence.CurrentValue = isCalled ? value : value - sequence.IncrementBy;
            if (isCalled)
            {
                _lastSequenceValue = value;
                _hasLastSequenceValue = true;
            }

            _sequenceValueAdvanced = true;
            return value;
        }
    }

    /// <summary>Gets the registered sequence definitions, ordered by name, for the catalog capture.</summary>
    /// <returns>The sequences, ordered by name.</returns>
    internal IReadOnlyList<SequenceDefinition> GetRegisteredSequences()
    {
        lock (_sequenceLock)
        {
            return [.. _sequences.Values.OrderBy(static sequence => sequence.Name, StringComparer.OrdinalIgnoreCase)];
        }
    }

    /// <summary>Re-seeds a sequence from persisted metadata (catalog restore, not DDL — works on a read-only database).</summary>
    /// <param name="name">Sequence name.</param>
    /// <param name="startWith">The declared start value.</param>
    /// <param name="incrementBy">The declared step.</param>
    /// <param name="currentValue">The value last handed out, or <see langword="null"/> before the first one.</param>
    internal void RegisterPersistedSequence(string name, long startWith, long incrementBy, long? currentValue)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        lock (_sequenceLock)
        {
            _sequences[name] = new SequenceDefinition(name, startWith, incrementBy) { CurrentValue = currentValue };
        }
    }

    /// <summary>Gets the registered sequence names.</summary>
    /// <returns>The names.</returns>
    public IReadOnlyList<string> GetSequenceNames()
    {
        lock (_sequenceLock)
        {
            return [.. _sequences.Keys];
        }
    }

    /// <summary>Checks whether a sequence is registered under this name.</summary>
    /// <param name="name">The sequence name.</param>
    /// <returns><see langword="true"/> when the sequence exists.</returns>
    public bool SequenceExists(string name)
    {
        lock (_sequenceLock)
        {
            return _sequences.ContainsKey(name);
        }
    }

    /// <summary>
    /// Reads a sequence name token by token: <c>seq</c>, or schema-qualified <c>sales.seq</c> with each part bare or
    /// quoted (<c>"sales"."seq"</c>). The parts are unquoted and joined with a dot, so every spelling registers and finds
    /// the same flat name — the one <c>NEXT VALUE FOR sales.seq</c> resolves (issue #874).
    /// </summary>
    private static string ReadSequenceName(List<string> tokens, ref int index)
    {
        var builder = new System.Text.StringBuilder(tokens[index++]);
        while (index < tokens.Count && tokens[index].StartsWith('.'))
        {
            builder.Append(tokens[index++]);
        }

        var raw = builder.ToString();

        var parts = new List<string>();
        int partStart = 0;
        char quote = '\0';
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (quote != '\0')
            {
                quote = c == quote ? '\0' : quote;
            }
            else if (c is '"' or '`' or '[')
            {
                quote = c == '[' ? ']' : c;
            }
            else if (c == '.')
            {
                parts.Add(UnquoteIdentifier(raw[partStart..i]));
                partStart = i + 1;
            }
        }

        parts.Add(UnquoteIdentifier(raw[partStart..]));
        return string.Join('.', parts);
    }

    private static long ReadSequenceNumber(List<string> tokens, int index, string option, string sequenceName)
    {
        if (index >= tokens.Count ||
            !long.TryParse(tokens[index], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
        {
            throw new InvalidOperationException($"CREATE SEQUENCE '{sequenceName}': {option} needs an integer value.");
        }

        return value;
    }

    private static bool NextSequenceWord(List<string> tokens, int index, string expected) =>
        index + 1 < tokens.Count && tokens[index + 1].Equals(expected, StringComparison.OrdinalIgnoreCase);

    private static bool SkipSequenceWords(List<string> tokens, ref int index, params string[] words)
    {
        if (index + words.Length > tokens.Count)
        {
            return false;
        }

        for (int i = 0; i < words.Length; i++)
        {
            if (!tokens[index + i].Equals(words[i], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        index += words.Length;
        return true;
    }

}

/// <summary>
/// In-memory definition of a sequence: its first value, its step and the value it last produced (<see langword="null"/>
/// until the first <c>NEXT VALUE FOR</c>, so a restored sequence continues where it left off).
/// </summary>
/// <param name="Name">Sequence name.</param>
/// <param name="StartWith">The first value <c>NEXT VALUE FOR</c> produces.</param>
/// <param name="IncrementBy">The step between consecutive values.</param>
public sealed record SequenceDefinition(string Name, long StartWith, long IncrementBy)
{
    /// <summary>Gets or sets the value last handed out, or <see langword="null"/> before the first one.</summary>
    public long? CurrentValue { get; set; }
}
