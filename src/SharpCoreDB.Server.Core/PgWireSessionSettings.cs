// <copyright file="PgWireSessionSettings.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Server.Core;

/// <summary>What a settings statement answered: rows, or an error, and the reported settings it changed.</summary>
internal sealed class PgSettingsOutcome
{
    /// <summary>Gets the command tag (<c>SET</c>, <c>SHOW</c>, <c>RESET</c>, <c>DISCARD ALL</c>).</summary>
    public required string Tag { get; init; }

    /// <summary>Gets the column a SHOW answers in, or <see langword="null"/> for a statement that returns no rows.</summary>
    public string? Column { get; init; }

    /// <summary>Gets the rows a SHOW answers: one value each, or a name, value and description for <c>SHOW ALL</c>.</summary>
    public IReadOnlyList<string?[]> Rows { get; init; } = [];

    /// <summary>Gets the columns of <c>SHOW ALL</c>, which answers in three.</summary>
    public IReadOnlyList<string>? Columns { get; init; }

    /// <summary>Gets the SQLSTATE of the error the statement raised, or <see langword="null"/>.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>Gets the error's message.</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>Gets the reported settings the statement changed, which the server sends as ParameterStatus.</summary>
    public IReadOnlyList<(string Name, string Value)> Reported { get; init; } = [];

    /// <summary>Gets a value indicating whether the statement was <c>DISCARD ALL</c>, which also closes prepared statements.</summary>
    public bool DiscardsAll { get; init; }

    /// <summary>Gets the column names of the rows.</summary>
    public IReadOnlyList<string> ColumnNames => Columns ?? (Column is null ? [] : [Column]);

    /// <summary>An error outcome.</summary>
    public static PgSettingsOutcome Error(string tag, string code, string message) => new() { Tag = tag, ErrorCode = code, ErrorMessage = message };
}

/// <summary>
/// One PostgreSQL wire connection's run-time settings, as <c>SET</c>, <c>SHOW</c>, <c>RESET</c> and <c>DISCARD</c> read
/// and write them, and its read-only state. PostgreSQL clients send these on their own: Npgsql's pool sends
/// <c>DISCARD ALL</c>, DB Deck <c>SET standard_conforming_strings</c> before its first query, pgAdmin and DBeaver
/// <c>SET search_path</c> and <c>SHOW</c>; the engine refused them all ("Unsupported SQL statement").
/// <para>
/// A setting the engine has no use for (a timeout, <c>search_path</c>, <c>application_name</c>) is kept and shown back;
/// one whose value the server cannot honour (<c>standard_conforming_strings = off</c>, another client encoding or
/// time zone) is refused rather than accepted and ignored. <c>default_transaction_read_only</c>, also given at
/// connect as <c>options='-c default_transaction_read_only=on'</c>, <c>SET TRANSACTION READ ONLY</c>,
/// <c>SET SESSION CHARACTERISTICS AS TRANSACTION READ ONLY</c> and <c>BEGIN READ ONLY</c> make the connection
/// refuse writes, as PostgreSQL does (SQLSTATE 25006): DB Deck opens its read-only connections that way and relies on
/// the server to hold them.
/// </para>
/// </summary>
internal sealed class PgWireSessionSettings
{
    private const string ReadOnlySetting = "default_transaction_read_only";
    private const string IsolationSetting = "default_transaction_isolation";
    private const string MinMessagesSetting = "client_min_messages";
    private const string NoticeLevel = "notice";
    private const string ClientEncodingSetting = "client_encoding";
    private const string StringsSetting = "standard_conforming_strings";
    private const string TimeZoneSetting = "TimeZone";
    private const string SetTag = "SET";
    private const string ResetTag = "RESET";
    private const string SessionWord = "SESSION";
    private const string SyntaxError = "42601";
    private const string EndOfInput = "syntax error at end of input";

    /// <summary>The settings and their values at connect, by name, case ignored.</summary>
    private static readonly Dictionary<string, string> Defaults = new(StringComparer.OrdinalIgnoreCase)
    {
        ["server_version"] = "16.0",
        ["server_version_num"] = "160000",
        ["server_encoding"] = "UTF8",
        [ClientEncodingSetting] = "UTF8",
        [StringsSetting] = "on",
        ["DateStyle"] = "ISO, MDY",
        ["IntervalStyle"] = "postgres",
        [TimeZoneSetting] = "UTC",
        ["integer_datetimes"] = "on",
        ["is_superuser"] = "off",
        ["in_hot_standby"] = "off",
        ["search_path"] = "\"$user\", public",
        [ReadOnlySetting] = "off",
        [IsolationSetting] = "read committed",
        ["default_transaction_deferrable"] = "off",
        ["application_name"] = string.Empty,
        ["statement_timeout"] = "0",
        ["lock_timeout"] = "0",
        ["idle_in_transaction_session_timeout"] = "0",
        ["idle_session_timeout"] = "0",
        ["extra_float_digits"] = "1",
        ["client_min_messages"] = "notice",
        ["bytea_output"] = "hex",
        ["max_identifier_length"] = "63",
        ["lc_messages"] = "C",
        ["lc_monetary"] = "C",
        ["lc_numeric"] = "C",
        ["lc_time"] = "C",
        ["lc_collate"] = "C",
        ["lc_ctype"] = "C",
        ["row_security"] = "on",
        ["synchronous_commit"] = "on",
        ["jit"] = "off",
        ["work_mem"] = "4MB",
        ["maintenance_work_mem"] = "64MB",
        ["timezone_abbreviations"] = "Default",
        ["xmloption"] = "content",
        ["backslash_quote"] = "safe_encoding",
        ["escape_string_warning"] = "on",
        ["check_function_bodies"] = "on",
        ["session_replication_role"] = "origin",
    };

    /// <summary>The settings ParameterStatus reports when they change, as PostgreSQL 16 marks them (GUC_REPORT).</summary>
    private static readonly HashSet<string> Reportable = new(StringComparer.OrdinalIgnoreCase)
    {
        "application_name", ClientEncodingSetting, "DateStyle", ReadOnlySetting, "in_hot_standby", "integer_datetimes",
        "IntervalStyle", "is_superuser", "server_encoding", "server_version", "session_authorization",
        StringsSetting, TimeZoneSetting,
    };

    /// <summary>The settings that are the server's own and cannot be changed by a session.</summary>
    private static readonly HashSet<string> Fixed = new(StringComparer.OrdinalIgnoreCase)
    {
        "server_version", "server_version_num", "server_encoding", "integer_datetimes", "is_superuser", "in_hot_standby",
        "max_identifier_length", "lc_collate", "lc_ctype",
    };

    private static readonly string[] UtcZones = ["UTC", "GMT", "Etc/UTC", "Etc/GMT", "Z", "Zulu", "UCT", "Universal", "+00", "+00:00", "0"];

    private readonly Dictionary<string, string> _values = new(Defaults, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The values <c>SET LOCAL</c> replaced — or <see langword="null"/> when there was none (a custom setting such as
    /// <c>app.tenant</c>) — put back when the transaction ends.
    /// </summary>
    private readonly Dictionary<string, string?> _local = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets the read-only mode the open transaction declared, or <see langword="null"/> when it declared none.</summary>
    public bool? TransactionReadOnly { get; private set; }

    /// <summary>Gets a value indicating whether the connection refuses writes now.</summary>
    public bool ReadOnly => TransactionReadOnly ?? IsOn(_values[ReadOnlySetting]);

    /// <summary>
    /// Gets the value of one setting, custom settings (a name with a dot) included, or <see langword="null"/> when this
    /// connection never set it — what the row-level policy's session tenant reads (<c>app.tenant</c>, issue #916).
    /// </summary>
    /// <param name="name">The setting's name.</param>
    /// <returns>The value, or <see langword="null"/>.</returns>
    public string? GetValue(string name) => _values.TryGetValue(name, out var value) ? value : null;

    /// <summary>The levels <c>client_min_messages</c> ranks, lowest first, as PostgreSQL ranks them.</summary>
    private static readonly string[] MessageLevels =
        ["debug5", "debug4", "debug3", "debug2", "debug1", "log", "notice", "warning", "error", "fatal", "panic"];

    /// <summary>
    /// Gets a value indicating whether a NOTICE reaches this client: <c>client_min_messages</c> at <c>notice</c> or
    /// below (<c>debug*</c>, <c>log</c>, <c>notice</c>) lets it through, <c>warning</c> and above suppresses it. A value
    /// the server does not rank leaves the default <c>notice</c> in force, so a client that never set the parameter —
    /// or set something this server does not know — still receives notices (issue #912).
    /// </summary>
    public bool NoticesEnabled
    {
        get
        {
            var level = _values.TryGetValue(MinMessagesSetting, out var configured) ? configured : NoticeLevel;
            var rank = Array.FindIndex(MessageLevels, candidate => candidate.Equals(level, StringComparison.OrdinalIgnoreCase));
            return rank <= Array.IndexOf(MessageLevels, NoticeLevel);
        }
    }

    /// <summary>
    /// Applies the settings given at connect in the startup packet: its parameters (<c>application_name</c>,
    /// <c>client_encoding</c> …) and the <c>-c name=value</c> options of its <c>options</c> parameter. A setting the
    /// server cannot honour is reported as the error a SET of it raises.
    /// </summary>
    /// <param name="parameters">The startup parameters.</param>
    /// <param name="userName">The connecting user, which <c>session_authorization</c> shows.</param>
    /// <returns>The first error, or <see langword="null"/>.</returns>
    /// <summary>Sets the fixed <c>is_superuser</c> parameter from the authenticated session role.</summary>
    /// <param name="isSuperuser">Whether the session has the configured Admin role.</param>
    public void SetSuperuser(bool isSuperuser) => _values["is_superuser"] = isSuperuser ? "on" : "off";

    public PgSettingsOutcome? ApplyStartup(IReadOnlyDictionary<string, string> parameters, string userName)
    {
        _values["session_authorization"] = userName;
        var given = parameters
            .Where(static p => p.Key is not ("user" or "database" or "options" or "replication") && Defaults.ContainsKey(p.Key) && !Fixed.Contains(p.Key))
            .Select(static p => (Name: p.Key, p.Value));
        var options = parameters.TryGetValue("options", out var text) ? OptionSettings(text) : [];
        foreach (var (name, value) in given.Concat(options))
        {
            if (Assign(name, value, SetTag) is { ErrorCode: not null } refused)
            {
                return refused;
            }
        }

        return null;
    }

    /// <summary>
    /// Runs a settings statement: <c>SET</c>, <c>SHOW</c>, <c>RESET</c> or <c>DISCARD</c>.
    /// </summary>
    /// <param name="sql">One statement.</param>
    /// <param name="inTransaction">Whether a transaction is open, explicit or implicit, which <c>SET LOCAL</c> and <c>SET TRANSACTION</c> act in.</param>
    /// <param name="inBlock">Whether an explicit transaction block is open, inside which <c>DISCARD ALL</c> is refused.</param>
    /// <param name="outcome">What it answered.</param>
    /// <returns><c>true</c> when the statement was a settings statement.</returns>
    public bool TryRun(string sql, bool inTransaction, bool inBlock, out PgSettingsOutcome outcome)
    {
        outcome = null!;
        var tokens = PgWireSql.Significant(sql);
        if (tokens.Count == 0 || tokens[0].Kind != PgTokenKind.Word)
        {
            return false;
        }

        // The words and values after the command, a trailing semicolon dropped.
        var words = tokens.Where(t => !(t.Kind == PgTokenKind.Symbol && sql[t.Start] == ';')).Select(t => t.Text(sql)).ToList();
        switch (words[0].ToUpperInvariant())
        {
            case SetTag:
                outcome = Set(words, inTransaction);
                return true;

            case "SHOW":
                outcome = Show(words);
                return true;

            case ResetTag:
                outcome = Reset(words);
                return true;

            case "DISCARD":
                outcome = Discard(words, inBlock);
                return true;

            default:
                return false;
        }
    }

    /// <summary>
    /// The columns a settings statement answers in, without running it: those of a SHOW, none for SET, RESET and
    /// DISCARD; <see langword="null"/> for any other statement. Describe reads it, before Execute runs the statement.
    /// </summary>
    /// <param name="sql">One statement.</param>
    /// <returns>The columns, or <see langword="null"/>.</returns>
    public IReadOnlyList<string>? Describe(string sql)
    {
        var tokens = PgWireSql.Significant(sql);
        if (tokens.Count == 0)
        {
            return null;
        }

        if (tokens[0].Is(sql, "SHOW"))
        {
            var words = tokens.Where(t => !(t.Kind == PgTokenKind.Symbol && sql[t.Start] == ';')).Select(t => t.Text(sql)).ToList();
            var shown = Show(words);
            return shown.ErrorCode is null ? shown.ColumnNames : [];
        }

        return tokens[0].Is(sql, SetTag) || tokens[0].Is(sql, ResetTag) || tokens[0].Is(sql, "DISCARD") ? [] : null;
    }

    /// <summary>
    /// Takes the modes a <c>BEGIN</c> or <c>START TRANSACTION</c> declares: <c>READ ONLY</c> or <c>READ WRITE</c>.
    /// </summary>
    /// <param name="sql">The statement that opened the transaction.</param>
    public void BeginTransaction(string sql)
    {
        var words = PgWireSql.Significant(sql).Select(t => t.Text(sql)).ToList();
        TransactionReadOnly = ReadOnlyMode(words, 1) ?? TransactionReadOnly;
    }

    /// <summary>Ends the transaction's own settings: its read-only mode and the values <c>SET LOCAL</c> gave.</summary>
    public void EndTransaction()
    {
        TransactionReadOnly = null;
        foreach (var (name, value) in _local)
        {
            if (value is null)
            {
                _values.Remove(name);
            }
            else
            {
                _values[name] = value;
            }
        }

        _local.Clear();
    }

    private PgSettingsOutcome Set(List<string> words, bool inTransaction)
    {
        var i = 1;
        var local = false;
        if (Is(words, i, SessionWord) && !Is(words, i + 1, "CHARACTERISTICS") && !Is(words, i + 1, "AUTHORIZATION"))
        {
            i++;
        }
        else if (Is(words, i, "LOCAL"))
        {
            local = true;
            i++;
        }

        if (Is(words, i, "TRANSACTION") && !Is(words, i + 1, "SNAPSHOT"))
        {
            return SetTransaction(words, i + 1, inTransaction);
        }

        if (Is(words, i, SessionWord) && Is(words, i + 1, "CHARACTERISTICS") && Is(words, i + 2, "AS") && Is(words, i + 3, "TRANSACTION"))
        {
            return ReadOnlyMode(words, i + 4) is { } sessionMode
                ? Assign(ReadOnlySetting, OnOff(sessionMode), SetTag)
                : new PgSettingsOutcome { Tag = SetTag };
        }

        if ((Is(words, i, SessionWord) && Is(words, i + 1, "AUTHORIZATION")) || Is(words, i, "ROLE"))
        {
            return PgSettingsOutcome.Error(SetTag, "0A000", "SET ROLE and SET SESSION AUTHORIZATION are not supported");
        }

        return SetValue(words, i, local, inTransaction);
    }

    /// <summary><c>SET TRANSACTION</c>'s modes, of which the read-only mode is kept for the open transaction.</summary>
    private PgSettingsOutcome SetTransaction(List<string> words, int start, bool inTransaction)
    {
        // Outside a transaction block PostgreSQL warns and changes nothing.
        if (!inTransaction || ReadOnlyMode(words, start) is not { } mode)
        {
            return new PgSettingsOutcome { Tag = SetTag };
        }

        if (TransactionReadOnly == true && !mode)
        {
            return PgSettingsOutcome.Error(SetTag, "25006", "transaction read-write mode must be set before any query");
        }

        TransactionReadOnly = mode;
        return new PgSettingsOutcome { Tag = SetTag };
    }

    /// <summary><c>SET [LOCAL] name {TO | =} value</c> from the name at <paramref name="i"/>.</summary>
    private PgSettingsOutcome SetValue(List<string> words, int i, bool local, bool inTransaction)
    {
        var (name, valueStart) = SetName(words, i);
        if (name is null)
        {
            return PgSettingsOutcome.Error(SetTag, SyntaxError, EndOfInput);
        }

        var value = JoinValue(words, valueStart);
        if (value.Length == 0)
        {
            return PgSettingsOutcome.Error(SetTag, SyntaxError, $"SET {name} needs a value");
        }

        if (local && !inTransaction)
        {
            return new PgSettingsOutcome { Tag = SetTag }; // a warning in PostgreSQL, and no change
        }

        if (local)
        {
            KeepUntilTransactionEnds(name);
        }

        var resets = value.Equals("DEFAULT", StringComparison.OrdinalIgnoreCase)
            || (value.Equals("LOCAL", StringComparison.OrdinalIgnoreCase) && name == TimeZoneSetting);
        return resets ? ResetOne(name, SetTag) : Assign(name, value, SetTag);
    }

    /// <summary>The setting a SET names at <paramref name="i"/>, and where its value starts.</summary>
    private static (string? Name, int ValueStart) SetName(List<string> words, int i)
    {
        if (Is(words, i, "TIME") && Is(words, i + 1, "ZONE"))
        {
            return (TimeZoneSetting, i + 2);
        }

        if (i >= words.Count)
        {
            return (null, i);
        }

        // A custom setting's name has a dot (app.tenant, issue #916): the tokenizer splits on it, so the parts are
        // joined back before the TO / = separator is looked for.
        var name = Unquote(words[i]);
        var next = i + 1;
        while (next + 1 < words.Count && words[next] == ".")
        {
            name += "." + Unquote(words[next + 1]);
            next += 2;
        }

        var to = next < words.Count && (words[next] == "=" || words[next].Equals("TO", StringComparison.OrdinalIgnoreCase));
        return (name, to ? next + 1 : next);
    }

    /// <summary>Keeps a setting's value from before the transaction's first <c>SET LOCAL</c> of it, to restore at its end.</summary>
    private void KeepUntilTransactionEnds(string name)
    {
        var canonical = CanonicalName(name);
        if (!_local.ContainsKey(canonical))
        {
            _local[canonical] = _values.TryGetValue(name, out var was) ? was : null;
        }
    }

    private PgSettingsOutcome Show(List<string> words)
    {
        if (Is(words, 1, "ALL"))
        {
            return new PgSettingsOutcome
            {
                Tag = "SHOW",
                Columns = ["name", "setting", "description"],
                Rows = [.. _values.OrderBy(static p => p.Key, StringComparer.OrdinalIgnoreCase).Select(static p => new string?[] { p.Key, p.Value, string.Empty })],
            };
        }

        var name = Is(words, 1, "TRANSACTION") && Is(words, 2, "ISOLATION") && Is(words, 3, "LEVEL")
            ? "transaction_isolation"
            : NamedSetting(words);
        if (name.Length == 0)
        {
            return PgSettingsOutcome.Error("SHOW", SyntaxError, EndOfInput);
        }

        string? value = name.ToLowerInvariant() switch
        {
            "transaction_read_only" => OnOff(ReadOnly),
            "transaction_isolation" => _values[IsolationSetting],
            "transaction_deferrable" => _values["default_transaction_deferrable"],
            _ => _values.TryGetValue(name, out var known) ? known : null,
        };

        return value is null
            ? PgSettingsOutcome.Error("SHOW", "42704", $"unrecognized configuration parameter \"{name}\"")
            : new PgSettingsOutcome { Tag = "SHOW", Column = name.ToLowerInvariant(), Rows = [[value]] };
    }

    private PgSettingsOutcome Reset(List<string> words)
    {
        if (Is(words, 1, "ALL"))
        {
            return ResetAll();
        }

        if (Is(words, 1, "ROLE") || (Is(words, 1, SessionWord) && Is(words, 2, "AUTHORIZATION")))
        {
            return new PgSettingsOutcome { Tag = ResetTag };
        }

        var setting = NamedSetting(words);
        return setting.Length == 0 ? PgSettingsOutcome.Error(ResetTag, SyntaxError, EndOfInput) : ResetOne(setting, ResetTag);
    }

    private PgSettingsOutcome ResetAll()
    {
        var reported = new List<(string, string)>();
        foreach (var name in _values.Keys.ToList())
        {
            if (!Fixed.Contains(name) && Defaults.TryGetValue(name, out var initial) && _values[name] != initial)
            {
                _values[name] = initial;
                if (Reportable.Contains(name))
                {
                    reported.Add((name, initial));
                }
            }
        }

        return new PgSettingsOutcome { Tag = ResetTag, Reported = reported };
    }

    /// <summary>The setting a SHOW or RESET names: <c>TIME ZONE</c> is <c>TimeZone</c>; empty when it names none.</summary>
    private static string NamedSetting(List<string> words)
    {
        if (Is(words, 1, "TIME") && Is(words, 2, "ZONE"))
        {
            return TimeZoneSetting;
        }

        return words.Count > 1 ? Unquote(words[1]) : string.Empty;
    }

    private PgSettingsOutcome Discard(List<string> words, bool inBlock)
    {
        if (!Is(words, 1, "ALL"))
        {
            // PLANS, SEQUENCES and TEMP: the server keeps none of them per session.
            return new PgSettingsOutcome { Tag = $"DISCARD {(words.Count > 1 ? words[1].ToUpperInvariant() : string.Empty)}".TrimEnd() };
        }

        if (inBlock)
        {
            return PgSettingsOutcome.Error("DISCARD ALL", "25001", "DISCARD ALL cannot run inside a transaction block");
        }

        var reset = ResetAll();
        return new PgSettingsOutcome { Tag = "DISCARD ALL", Reported = reset.Reported, DiscardsAll = true };
    }

    private PgSettingsOutcome ResetOne(string name, string tag)
    {
        var canonical = CanonicalName(name);
        if (!Defaults.TryGetValue(canonical, out var initial))
        {
            return Unknown(name, tag);
        }

        if (Fixed.Contains(canonical))
        {
            return PgSettingsOutcome.Error(tag, "55P02", $"parameter \"{name}\" cannot be changed");
        }

        _values[canonical] = initial;
        return new PgSettingsOutcome { Tag = tag, Reported = Reportable.Contains(canonical) ? [(canonical, initial)] : [] };
    }

    /// <summary>Gives a setting a value, refusing one the server cannot honour.</summary>
    private PgSettingsOutcome Assign(string name, string value, string tag)
    {
        var canonical = CanonicalName(name);
        if (!Defaults.ContainsKey(canonical) && !canonical.Contains('.', StringComparison.Ordinal) && !IsPlannerSetting(canonical))
        {
            return Unknown(name, tag);
        }

        if (Fixed.Contains(canonical))
        {
            return PgSettingsOutcome.Error(tag, "55P02", $"parameter \"{name}\" cannot be changed");
        }

        var refused = canonical.ToLowerInvariant() switch
        {
            StringsSetting when !IsOn(value) => "standard_conforming_strings = off is not supported: the server reads backslashes in strings as data",
            ClientEncodingSetting when !IsUtf8(value) => $"client encoding \"{value}\" is not supported: the server speaks UTF8 only",
            "timezone" when !UtcZones.Contains(value.Trim(), StringComparer.OrdinalIgnoreCase) => $"time zone \"{value}\" is not supported: the server reports times in UTC",
            "datestyle" when !value.Contains("ISO", StringComparison.OrdinalIgnoreCase) => $"DateStyle \"{value}\" is not supported: the server writes dates in ISO format",
            "bytea_output" when !value.Equals("hex", StringComparison.OrdinalIgnoreCase) => $"bytea_output \"{value}\" is not supported: the server writes bytea in hex",
            "intervalstyle" when !value.Equals("postgres", StringComparison.OrdinalIgnoreCase) => $"IntervalStyle \"{value}\" is not supported",
            "default_transaction_read_only" or "default_transaction_deferrable" or "row_security" or "jit" or "escape_string_warning"
                or "check_function_bodies" when !IsBoolean(value) => $"parameter \"{name}\" requires a Boolean value",
            _ => null,
        };

        if (refused is not null)
        {
            return PgSettingsOutcome.Error(tag, refused.StartsWith("parameter", StringComparison.Ordinal) ? "22023" : "0A000", refused);
        }

        if (canonical.Equals(ClientEncodingSetting, StringComparison.OrdinalIgnoreCase))
        {
            value = "UTF8";
        }
        else if (canonical.Equals(TimeZoneSetting, StringComparison.OrdinalIgnoreCase))
        {
            value = "UTC";
        }
        else if (canonical.Equals(ReadOnlySetting, StringComparison.OrdinalIgnoreCase) || canonical.Equals(StringsSetting, StringComparison.OrdinalIgnoreCase))
        {
            value = OnOff(IsOn(value));
        }

        _values[canonical] = value;
        return new PgSettingsOutcome { Tag = tag, Reported = Reportable.Contains(canonical) ? [(canonical, value)] : [] };
    }

    private static PgSettingsOutcome Unknown(string name, string tag) =>
        PgSettingsOutcome.Error(tag, "42704", $"unrecognized configuration parameter \"{name}\"");

    /// <summary>The setting's name as the server keeps it (<c>datestyle</c> is <c>DateStyle</c>).</summary>
    private static string CanonicalName(string name) =>
        Defaults.Keys.FirstOrDefault(k => k.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? name.ToLowerInvariant();

    /// <summary>The planner's own settings (<c>enable_seqscan</c>, <c>random_page_cost</c> …), which this server's planner does not read.</summary>
    private static bool IsPlannerSetting(string name) =>
        name.StartsWith("enable_", StringComparison.OrdinalIgnoreCase) || name.EndsWith("_cost", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("geqo", StringComparison.OrdinalIgnoreCase);

    /// <summary>The read-only mode among transaction modes from <paramref name="start"/>: <c>READ ONLY</c>, <c>READ WRITE</c>, or none.</summary>
    private static bool? ReadOnlyMode(List<string> words, int start)
    {
        bool? mode = null;
        for (var i = start; i + 1 < words.Count; i++)
        {
            if (words[i].Equals("READ", StringComparison.OrdinalIgnoreCase) && !(i > 0 && words[i - 1].Equals("LEVEL", StringComparison.OrdinalIgnoreCase)))
            {
                if (words[i + 1].Equals("ONLY", StringComparison.OrdinalIgnoreCase))
                {
                    mode = true;
                }
                else if (words[i + 1].Equals("WRITE", StringComparison.OrdinalIgnoreCase))
                {
                    mode = false;
                }
            }
        }

        return mode;
    }

    /// <summary>
    /// A SET's value from its words: a list's items joined by <c>", "</c>, a sign kept on its number (<c>-1</c>), a
    /// unit on its number (<c>'10s'</c> or <c>10 s</c>).
    /// </summary>
    private static string JoinValue(List<string> words, int start)
    {
        var items = new List<string>();
        var item = new System.Text.StringBuilder();
        for (var i = start; i < words.Count; i++)
        {
            var word = words[i];
            if (word == ",")
            {
                items.Add(item.ToString());
                item.Clear();
                continue;
            }

            if (item.Length > 0 && item[^1] is not ('-' or '+'))
            {
                item.Append(' ');
            }

            item.Append(Unquote(word));
        }

        items.Add(item.ToString());
        return string.Join(", ", items.Where(static v => v.Length > 0));
    }

    private static bool Is(List<string> words, int i, string word) => i < words.Count && words[i].Equals(word, StringComparison.OrdinalIgnoreCase);

    private static string Unquote(string word)
    {
        if (word.Length >= 2 && ((word[0] == '\'' && word[^1] == '\'') || (word[0] == '"' && word[^1] == '"')))
        {
            return word[1..^1].Replace(word[0].ToString() + word[0], word[0].ToString(), StringComparison.Ordinal);
        }

        return word.Length >= 3 && word[0] is 'E' or 'e' && word[1] == '\'' && word[^1] == '\'' ? word[2..^1] : word;
    }

    private static string OnOff(bool on) => on ? "on" : "off";

    /// <summary>
    /// The <c>-c name=value</c> (or <c>--name=value</c>) settings an <c>options</c> startup parameter carries; the
    /// dialect, which <c>SessionDialectSelection</c> reads, left out.
    /// </summary>
    private static IEnumerable<(string Name, string Value)> OptionSettings(string options)
    {
        var tokens = options.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var i = 0;
        while (i < tokens.Length)
        {
            var token = tokens[i];
            if (token is "-c" or "--command" && i + 1 < tokens.Length)
            {
                i++;
                token = tokens[i];
            }
            else if (token.StartsWith("-c", StringComparison.Ordinal) || token.StartsWith("--", StringComparison.Ordinal))
            {
                token = token[2..];
            }

            i++;
            var equals = token.IndexOf('=', StringComparison.Ordinal);
            var name = equals > 0 ? token[..equals].Replace('-', '_') : null;
            if (name is not null && !name.Equals("dialect", StringComparison.OrdinalIgnoreCase) && !name.Equals("sql_dialect", StringComparison.OrdinalIgnoreCase))
            {
                yield return (name, token[(equals + 1)..]);
            }
        }
    }

    private static bool IsOn(string value) => value.Trim().ToLowerInvariant() is "on" or "true" or "yes" or "1" or "t" or "y";

    private static bool IsBoolean(string value) => value.Trim().ToLowerInvariant() is "on" or "off" or "true" or "false" or "yes" or "no" or "1" or "0" or "t" or "f" or "y" or "n";

    private static bool IsUtf8(string value) => value.Trim().Replace("-", string.Empty, StringComparison.Ordinal).ToUpperInvariant() is "UTF8" or "UNICODE";
}
