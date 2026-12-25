// <copyright file="PgPolicySql.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Server.Core;

/// <summary>The row-level security statement a client sent (issue #916, option A of the design).</summary>
internal enum PgPolicyCommand
{
    /// <summary><c>CREATE POLICY name ON table USING (column = current_tenant())</c>.</summary>
    CreatePolicy,

    /// <summary><c>DROP POLICY [IF EXISTS] name ON table</c>.</summary>
    DropPolicy,

    /// <summary><c>ALTER TABLE table ENABLE ROW LEVEL SECURITY</c>.</summary>
    EnableRowSecurity,

    /// <summary><c>ALTER TABLE table DISABLE ROW LEVEL SECURITY</c>.</summary>
    DisableRowSecurity,

    /// <summary>
    /// A CREATE POLICY / DROP POLICY / ALTER TABLE … ROW LEVEL SECURITY statement outside the supported shape; the
    /// handler answers <see cref="PgPolicyCall.ErrorMessage"/> instead of handing the statement to the engine.
    /// </summary>
    Unsupported,
}

/// <summary>One parsed row-level security statement (issue #916).</summary>
/// <param name="Command">The statement's command.</param>
/// <param name="PolicyName">The policy's name (CREATE POLICY, DROP POLICY).</param>
/// <param name="TableName">The table the policy applies to, without a schema qualifier.</param>
/// <param name="DiscriminatorColumn">The discriminator column of the USING predicate (CREATE POLICY).</param>
/// <param name="IfExists">Whether DROP POLICY carried IF EXISTS.</param>
/// <param name="ErrorMessage">Why the statement is outside the supported shape, when <see cref="Command"/> is
/// <see cref="PgPolicyCommand.Unsupported"/>.</param>
internal sealed record PgPolicyCall(
    PgPolicyCommand Command,
    string PolicyName,
    string TableName,
    string DiscriminatorColumn,
    bool IfExists,
    string? ErrorMessage = null)
{
    /// <summary>Gets a value indicating whether the statement is inside the supported shape.</summary>
    public bool IsSupported => Command != PgPolicyCommand.Unsupported;
}

/// <summary>
/// Recognises the SQL surface of row-level security (issue #916, the bridge onto the discriminator-column policy
/// model): <c>CREATE POLICY name ON table USING (column = current_tenant())</c> — or
/// <c>current_setting('app.tenant')</c> — with an optional <c>WITH CHECK</c> of the same shape,
/// <c>DROP POLICY [IF EXISTS] name ON table</c>, and <c>ALTER TABLE table ENABLE | DISABLE ROW LEVEL SECURITY</c>.
/// A statement that is one of these but outside the supported shape (another predicate, another clause) is answered
/// as <see cref="PgPolicyCommand.Unsupported"/> with a message naming what is supported, never accepted silently.
/// Anything else goes to the engine unchanged.
/// </summary>
internal static partial class PgPolicySql
{
    /// <summary>The setting a predicate names as the session tenant when it does not use the function.</summary>
    public const string TenantSetting = "app.tenant";

    /// <summary>Parses one statement as a row-level security statement.</summary>
    /// <param name="sql">The statement.</param>
    /// <param name="call">The call when the statement is one.</param>
    /// <returns>Whether the statement is a row-level security statement.</returns>
    public static bool TryParse(string sql, out PgPolicyCall call)
    {
        call = null!;
        if (string.IsNullOrWhiteSpace(sql))
        {
            return false;
        }

        var text = sql.Trim().TrimEnd(';').TrimEnd();
        var position = 0;
        var first = ReadWord(text, ref position);
        if (first.Equals("CREATE", StringComparison.OrdinalIgnoreCase) || first.Equals("DROP", StringComparison.OrdinalIgnoreCase))
        {
            SkipWhitespace(text, ref position);
            if (!ReadWord(text, ref position).Equals("POLICY", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return first.Equals("CREATE", StringComparison.OrdinalIgnoreCase)
                ? TryParseCreate(text, ref position, out call)
                : TryParseDrop(text, ref position, out call);
        }

        if (first.Equals("ALTER", StringComparison.OrdinalIgnoreCase))
        {
            SkipWhitespace(text, ref position);
            if (!ReadWord(text, ref position).Equals("TABLE", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return TryParseAlterTable(text, ref position, out call);
        }

        return false;
    }

    private static PgPolicyCall Unsupported(string message) =>
        new(PgPolicyCommand.Unsupported, string.Empty, string.Empty, string.Empty, false, message);

    private static bool TryParseCreate(string text, ref int position, out PgPolicyCall call)
    {
        if (!TryReadIdentifier(text, ref position, out var policyName))
        {
            call = Unsupported("CREATE POLICY needs a policy name, then ON <table>");
            return true;
        }

        SkipWhitespace(text, ref position);
        if (!ReadWord(text, ref position).Equals("ON", StringComparison.OrdinalIgnoreCase) ||
            !TryReadTableName(text, ref position, out var tableName))
        {
            call = Unsupported("CREATE POLICY needs ON <table> after the policy name");
            return true;
        }

        SkipWhitespace(text, ref position);
        if (!ReadWord(text, ref position).Equals("USING", StringComparison.OrdinalIgnoreCase))
        {
            call = Unsupported("CREATE POLICY supports USING (<column> = current_tenant()): the discriminator-column policy model needs a USING predicate");
            return true;
        }

        if (!TryReadPredicate(text, ref position, out var column, out var error))
        {
            call = Unsupported(error);
            return true;
        }

        SkipWhitespace(text, ref position);
        if (position < text.Length)
        {
            if (!ReadWord(text, ref position).Equals("WITH", StringComparison.OrdinalIgnoreCase))
            {
                call = Unsupported(OnlyClauses);
                return true;
            }

            SkipWhitespace(text, ref position);
            if (!ReadWord(text, ref position).Equals("CHECK", StringComparison.OrdinalIgnoreCase))
            {
                call = Unsupported(OnlyClauses);
                return true;
            }

            if (!TryReadPredicate(text, ref position, out var checkColumn, out var checkError))
            {
                call = Unsupported(checkError);
                return true;
            }

            if (!string.Equals(checkColumn, column, StringComparison.OrdinalIgnoreCase))
            {
                call = Unsupported($"WITH CHECK must name the same discriminator column as USING (expected '{column}', got '{checkColumn}')");
                return true;
            }

            SkipWhitespace(text, ref position);
            if (position < text.Length)
            {
                call = Unsupported(OnlyClauses);
                return true;
            }
        }

        call = new PgPolicyCall(PgPolicyCommand.CreatePolicy, policyName, tableName, column, false);
        return true;
    }

    private const string OnlyClauses =
        "CREATE POLICY supports USING (<column> = current_tenant()) and an optional WITH CHECK of the same shape; the statement carries another clause";

    private static bool TryParseDrop(string text, ref int position, out PgPolicyCall call)
    {
        SkipWhitespace(text, ref position);
        var ifExists = false;
        var save = position;
        if (ReadWord(text, ref position).Equals("IF", StringComparison.OrdinalIgnoreCase))
        {
            SkipWhitespace(text, ref position);
            if (!ReadWord(text, ref position).Equals("EXISTS", StringComparison.OrdinalIgnoreCase))
            {
                call = Unsupported("DROP POLICY supports [IF EXISTS] <policy> ON <table>");
                return true;
            }

            ifExists = true;
            SkipWhitespace(text, ref position);
        }
        else
        {
            position = save;
        }

        if (!TryReadIdentifier(text, ref position, out var policyName))
        {
            call = Unsupported("DROP POLICY needs a policy name, then ON <table>");
            return true;
        }

        SkipWhitespace(text, ref position);
        if (!ReadWord(text, ref position).Equals("ON", StringComparison.OrdinalIgnoreCase) ||
            !TryReadTableName(text, ref position, out var tableName))
        {
            call = Unsupported("DROP POLICY needs ON <table> after the policy name");
            return true;
        }

        SkipWhitespace(text, ref position);
        if (position != text.Length)
        {
            call = Unsupported("DROP POLICY supports [IF EXISTS] <policy> ON <table>; the statement carries another clause");
            return true;
        }

        call = new PgPolicyCall(PgPolicyCommand.DropPolicy, policyName, tableName, string.Empty, ifExists);
        return true;
    }

    private static bool TryParseAlterTable(string text, ref int position, out PgPolicyCall call)
    {
        call = null!;
        SkipWhitespace(text, ref position);
        if (!TryReadTableName(text, ref position, out var tableName))
        {
            return false; // an ALTER TABLE this reader cannot follow goes to the engine unchanged
        }

        SkipWhitespace(text, ref position);
        var action = ReadWord(text, ref position);
        var enable = action.Equals("ENABLE", StringComparison.OrdinalIgnoreCase);
        var disable = action.Equals("DISABLE", StringComparison.OrdinalIgnoreCase);
        if ((!enable && !disable) ||
            !ReadWord(text, ref position).Equals("ROW", StringComparison.OrdinalIgnoreCase) ||
            !ReadWord(text, ref position).Equals("LEVEL", StringComparison.OrdinalIgnoreCase) ||
            !ReadWord(text, ref position).Equals("SECURITY", StringComparison.OrdinalIgnoreCase))
        {
            return false; // another ALTER TABLE action is none of this surface's business
        }

        SkipWhitespace(text, ref position);
        if (position != text.Length)
        {
            call = Unsupported("ALTER TABLE supports ENABLE ROW LEVEL SECURITY and DISABLE ROW LEVEL SECURITY, with nothing after");
            return true;
        }

        call = new PgPolicyCall(
            enable ? PgPolicyCommand.EnableRowSecurity : PgPolicyCommand.DisableRowSecurity,
            string.Empty,
            tableName,
            string.Empty,
            false);
        return true;
    }

    /// <summary>
    /// Reads a USING / WITH CHECK predicate: <c>(column = current_tenant())</c> or
    /// <c>(column = current_setting('app.tenant'))</c>. Anything else is refused with a message that names what is
    /// supported.
    /// </summary>
    private static bool TryReadPredicate(string text, ref int position, out string column, out string error)
    {
        column = string.Empty;
        error = string.Empty;
        SkipWhitespace(text, ref position);
        if (position >= text.Length || text[position] != '(')
        {
            error = "the predicate must be parenthesized: (<column> = current_tenant())";
            return false;
        }

        position++;
        if (!TryReadIdentifier(text, ref position, out column))
        {
            error = "the predicate starts with the discriminator column: (<column> = current_tenant())";
            return false;
        }

        SkipWhitespace(text, ref position);
        if (position >= text.Length || text[position] != '=')
        {
            error = $"only <column> = current_tenant() (or current_setting('{TenantSetting}')) is supported; other predicates are refused rather than accepted silently";
            return false;
        }

        position++;
        var function = ReadWord(text, ref position);
        if (function.Equals("current_tenant", StringComparison.OrdinalIgnoreCase))
        {
            if (!ReadEmptyCall(text, ref position))
            {
                error = "current_tenant() takes no arguments";
                return false;
            }
        }
        else if (function.Equals("current_setting", StringComparison.OrdinalIgnoreCase))
        {
            SkipWhitespace(text, ref position);
            if (position >= text.Length || text[position] != '(')
            {
                error = $"current_setting('{TenantSetting}') takes the setting name";
                return false;
            }

            position++;
            if (!TryReadStringLiteral(text, ref position, out var setting) ||
                !string.Equals(setting, TenantSetting, StringComparison.Ordinal))
            {
                error = $"only current_setting('{TenantSetting}') is supported as the session tenant";
                return false;
            }

            SkipWhitespace(text, ref position);
            if (position >= text.Length || text[position] != ')')
            {
                error = $"current_setting('{TenantSetting}') takes one argument";
                return false;
            }

            position++;
        }
        else
        {
            error = $"only <column> = current_tenant() (or current_setting('{TenantSetting}')) is supported; '{function}' is refused rather than accepted silently";
            return false;
        }

        SkipWhitespace(text, ref position);
        if (position >= text.Length || text[position] != ')')
        {
            error = "the predicate ends after the tenant expression: (<column> = current_tenant())";
            return false;
        }

        position++;
        return true;
    }

    private static bool ReadEmptyCall(string text, ref int position)
    {
        SkipWhitespace(text, ref position);
        if (position >= text.Length || text[position] != '(')
        {
            return false;
        }

        position++;
        SkipWhitespace(text, ref position);
        if (position >= text.Length || text[position] != ')')
        {
            return false;
        }

        position++;
        return true;
    }

    private static string ReadWord(string text, ref int position)
    {
        SkipWhitespace(text, ref position);
        var start = position;
        while (position < text.Length && (char.IsLetter(text[position]) || text[position] == '_'))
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

    /// <summary>Reads an identifier: double-quoted keeps its case, bare folds to lower case, as PostgreSQL folds it.</summary>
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

    /// <summary>Reads a table name: an identifier, optionally schema-qualified — <c>public.orders</c>'s last part wins.</summary>
    private static bool TryReadTableName(string text, ref int position, out string tableName)
    {
        if (!TryReadIdentifier(text, ref position, out tableName))
        {
            return false;
        }

        while (true)
        {
            SkipWhitespace(text, ref position);
            if (position >= text.Length || text[position] != '.')
            {
                return true;
            }

            position++;
            if (!TryReadIdentifier(text, ref position, out var next))
            {
                return false;
            }

            tableName = next;
        }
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
