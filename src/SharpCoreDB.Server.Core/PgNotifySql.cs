// <copyright file="PgNotifySql.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Server.Core;

/// <summary>The LISTEN/NOTIFY statement a client sent (issue #915).</summary>
internal enum PgNotifyCommand
{
    /// <summary><c>LISTEN channel</c> — subscribe the session to the channel.</summary>
    Listen,

    /// <summary><c>UNLISTEN channel</c> — end one subscription.</summary>
    Unlisten,

    /// <summary><c>UNLISTEN *</c> — end every subscription of the session.</summary>
    UnlistenAll,

    /// <summary><c>NOTIFY channel [, 'payload']</c> — notify, at commit inside a transaction.</summary>
    Notify,

    /// <summary><c>SELECT pg_notify('channel' [, 'payload'])</c> — the function form of NOTIFY.</summary>
    NotifyFunction,
}

/// <summary>One parsed LISTEN/NOTIFY statement: the command, the channel and the payload (issue #915).</summary>
/// <param name="Command">The statement's command.</param>
/// <param name="Channel">The channel, unquoted identifiers folded to lower case as PostgreSQL folds them.</param>
/// <param name="Payload">The payload, empty when the statement carried none.</param>
internal sealed record PgNotifyCall(PgNotifyCommand Command, string Channel, string Payload)
{
    /// <summary>Gets a value indicating whether the statement notifies (<c>NOTIFY</c> or <c>pg_notify</c>).</summary>
    public bool IsNotification => Command is PgNotifyCommand.Notify or PgNotifyCommand.NotifyFunction;

    /// <summary>Gets a value indicating whether the statement answers a row (<c>SELECT pg_notify(…)</c>: void).</summary>
    public bool ReturnsRows => Command == PgNotifyCommand.NotifyFunction;
}

/// <summary>
/// Recognises the LISTEN/NOTIFY statements of the PostgreSQL wire endpoint (issue #915):
/// <c>LISTEN channel</c>, <c>UNLISTEN channel</c>, <c>UNLISTEN *</c>, <c>NOTIFY channel [, 'payload']</c> and
/// <c>SELECT pg_notify('channel' [, 'payload'])</c>. A channel is an identifier — quoted keeps its case, unquoted folds
/// to lower case, as in PostgreSQL — and a payload is a single-quoted string literal (<c>''</c> is a quote). Anything
/// else goes to the engine unchanged.
/// </summary>
internal static class PgNotifySql
{
    /// <summary>PostgreSQL's payload limit: 8000 bytes.</summary>
    public const int MaxPayloadBytes = 8000;

    /// <summary>PostgreSQL's channel-name limit: <c>NAMEDATALEN - 1</c> bytes.</summary>
    public const int MaxChannelBytes = 63;

    /// <summary>PostgreSQL's <c>text</c> type OID: the (empty) answer of <c>pg_notify</c>.</summary>
    public const int TextOid = 25;

    /// <summary>Parses one statement as a LISTEN/NOTIFY statement.</summary>
    /// <param name="sql">The statement.</param>
    /// <param name="call">The call when the statement is one.</param>
    /// <returns>Whether the statement is a LISTEN/NOTIFY statement.</returns>
    public static bool TryParse(string sql, out PgNotifyCall call)
    {
        call = null!;
        if (string.IsNullOrWhiteSpace(sql))
        {
            return false;
        }

        var text = sql.Trim().TrimEnd(';').TrimEnd();
        if (text.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
        {
            return TryParseNotifyFunction(text, out call);
        }

        var position = 0;
        var word = ReadWord(text, ref position);
        if (word.Equals("LISTEN", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryReadIdentifier(text, ref position, out var channel))
            {
                return false;
            }

            SkipWhitespace(text, ref position);
            if (position != text.Length)
            {
                return false;
            }

            call = new PgNotifyCall(PgNotifyCommand.Listen, channel, string.Empty);
            return true;
        }

        if (word.Equals("UNLISTEN", StringComparison.OrdinalIgnoreCase))
        {
            SkipWhitespace(text, ref position);
            if (position < text.Length && text[position] == '*')
            {
                position++;
                SkipWhitespace(text, ref position);
                if (position != text.Length)
                {
                    return false;
                }

                call = new PgNotifyCall(PgNotifyCommand.UnlistenAll, "*", string.Empty);
                return true;
            }

            if (!TryReadIdentifier(text, ref position, out var channel))
            {
                return false;
            }

            SkipWhitespace(text, ref position);
            if (position != text.Length)
            {
                return false;
            }

            call = new PgNotifyCall(PgNotifyCommand.Unlisten, channel, string.Empty);
            return true;
        }

        if (word.Equals("NOTIFY", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryReadIdentifier(text, ref position, out var channel))
            {
                return false;
            }

            var payload = string.Empty;
            SkipWhitespace(text, ref position);
            if (position < text.Length)
            {
                if (text[position] != ',')
                {
                    return false;
                }

                position++;
                if (!TryReadStringLiteral(text, ref position, out payload))
                {
                    return false;
                }
            }

            SkipWhitespace(text, ref position);
            if (position != text.Length)
            {
                return false;
            }

            call = new PgNotifyCall(PgNotifyCommand.Notify, channel, payload);
            return true;
        }

        return false;
    }

    private static bool TryParseNotifyFunction(string text, out PgNotifyCall call)
    {
        call = null!;
        var position = 0;
        var word = ReadWord(text, ref position);
        if (!word.Equals("SELECT", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        SkipWhitespace(text, ref position);
        const string Function = "pg_notify";
        if (position + Function.Length > text.Length ||
            !string.Equals(text.Substring(position, Function.Length), Function, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        position += Function.Length;
        SkipWhitespace(text, ref position);
        if (position >= text.Length || text[position] != '(')
        {
            return false;
        }

        position++;
        if (!TryReadStringLiteral(text, ref position, out var channel))
        {
            return false;
        }

        var payload = string.Empty;
        SkipWhitespace(text, ref position);
        if (position < text.Length && text[position] == ',')
        {
            position++;
            if (!TryReadStringLiteral(text, ref position, out payload))
            {
                return false;
            }

            SkipWhitespace(text, ref position);
        }

        if (position >= text.Length || text[position] != ')')
        {
            return false;
        }

        position++;
        SkipWhitespace(text, ref position);
        if (position != text.Length)
        {
            return false;
        }

        call = new PgNotifyCall(PgNotifyCommand.NotifyFunction, channel, payload);
        return true;
    }

    private static string ReadWord(string text, ref int position)
    {
        var start = position;
        while (position < text.Length && char.IsLetter(text[position]))
        {
            position++;
        }

        return text[start..position];
    }

    private static void SkipWhitespace(string text, ref int position)
    {
        while (position < text.Length && char.IsWhiteSpace(text[position]))
        {
            position++;
        }
    }

    /// <summary>
    /// Reads one identifier: double-quoted keeps its case (<c>""</c> is a quote), bare folds to lower case, as
    /// PostgreSQL folds it. Leaves the position just past the identifier.
    /// </summary>
    private static bool TryReadIdentifier(string text, ref int position, out string identifier)
    {
        identifier = string.Empty;
        SkipWhitespace(text, ref position);
        if (position >= text.Length)
        {
            return false;
        }

        if (text[position] == '"')
        {
            var builder = new System.Text.StringBuilder();
            position++;
            while (position < text.Length)
            {
                if (text[position] == '"')
                {
                    if (position + 1 < text.Length && text[position + 1] == '"')
                    {
                        builder.Append('"');
                        position += 2;
                        continue;
                    }

                    position++;
                    identifier = builder.ToString();
                    return identifier.Length > 0;
                }

                builder.Append(text[position]);
                position++;
            }

            return false;
        }

        var start = position;
        if (!char.IsLetter(text[position]) && text[position] != '_')
        {
            return false;
        }

        while (position < text.Length && (char.IsLetterOrDigit(text[position]) || text[position] is '_' or '$'))
        {
            position++;
        }

        identifier = text[start..position].ToLowerInvariant();
        return true;
    }

    /// <summary>Reads a single-quoted string literal (<c>''</c> is a quote).</summary>
    private static bool TryReadStringLiteral(string text, ref int position, out string value)
    {
        value = string.Empty;
        SkipWhitespace(text, ref position);
        if (position >= text.Length || text[position] != '\'')
        {
            return false;
        }

        var builder = new System.Text.StringBuilder();
        position++;
        while (position < text.Length)
        {
            if (text[position] == '\'')
            {
                if (position + 1 < text.Length && text[position + 1] == '\'')
                {
                    builder.Append('\'');
                    position += 2;
                    continue;
                }

                position++;
                value = builder.ToString();
                return true;
            }

            builder.Append(text[position]);
            position++;
        }

        return false;
    }
}
