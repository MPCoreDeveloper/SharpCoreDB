// <copyright file="PgWireStatementClassifier.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using SharpCoreDB.Server.Core.Catalog;

namespace SharpCoreDB.Server.Core.Security;

/// <summary>Authorization-relevant capabilities of one PostgreSQL-wire statement.</summary>
[Flags]
internal enum PgWireStatementCapabilities
{
    None = 0,
    Read = 1 << 0,
    Write = 1 << 1,
    Ddl = 1 << 2,
    RowLock = 1 << 3,
    SequenceMutation = 1 << 4,
    PolicyAdmin = 1 << 5,
    TransactionControl = 1 << 6,
    SessionControl = 1 << 7,
    CatalogRead = 1 << 8,
    AdminCatalog = 1 << 9,
}

/// <summary>The permissions and capabilities one statement requires.</summary>
internal sealed record PgWireStatementClassification(
    string Operation,
    PgWireStatementCapabilities Capabilities,
    Permission RequiredRolePermission,
    DatabasePermission RequiredDatabasePermission,
    bool RequiresAdminRole);

/// <summary>
/// Classifies one PostgreSQL-wire statement without executing it. Comments and literals are ignored through the
/// existing <see cref="PgWireSql"/> tokenizer; an unclassified statement is treated as an administrative operation.
/// </summary>
internal static class PgWireStatementClassifier
{
    private static readonly HashSet<string> AdminCatalogSources = new(StringComparer.OrdinalIgnoreCase)
    {
        "pg_authid",
        "pg_shadow",
        "pg_user_mapping",
        "pg_largeobject_metadata",
    };

    private static readonly HashSet<string> AdminOnlyCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "COPY", "GRANT", "REVOKE", "COMMENT", "SECURITY", "VACUUM", "ANALYZE", "ANALYSE",
        "REINDEX", "CLUSTER", "CHECKPOINT", "REFRESH",
    };

    /// <summary>Classifies <paramref name="sql"/> for authorization.</summary>
    public static PgWireStatementClassification Classify(string sql)
    {
        var text = (sql ?? string.Empty).Trim().TrimEnd(';').Trim();
        var tokens = PgWireSql.Significant(text);
        if (tokens.Count == 0)
        {
            return new PgWireStatementClassification(
                "EMPTY",
                PgWireStatementCapabilities.Read,
                Permission.Read,
                DatabasePermission.Select,
                RequiresAdminRole: false);
        }

        if (PgPolicySql.TryParse(text, out var policy))
        {
            var operation = policy.Command switch
            {
                PgPolicyCommand.CreatePolicy => "CREATE POLICY",
                PgPolicyCommand.DropPolicy => "DROP POLICY",
                PgPolicyCommand.EnableRowSecurity => "ALTER TABLE ENABLE ROW LEVEL SECURITY",
                PgPolicyCommand.DisableRowSecurity => "ALTER TABLE DISABLE ROW LEVEL SECURITY",
                _ => "POLICY",
            };

            return new PgWireStatementClassification(
                operation,
                PgWireStatementCapabilities.PolicyAdmin,
                Permission.SchemaModify,
                DatabasePermission.Admin,
                RequiresAdminRole: true);
        }

        var transaction = PgWireTransaction.Classify(text);
        if (transaction != PgTransactionCommand.None)
        {
            return new PgWireStatementClassification(
                TransactionOperation(transaction),
                PgWireStatementCapabilities.TransactionControl,
                Permission.Read,
                DatabasePermission.Connect,
                RequiresAdminRole: false);
        }

        if (PgNotifySql.TryParse(text, out _))
        {
            return SessionControl();
        }

        if (PgAdvisoryLocks.TryParse(text, out _) || PgAdvisoryLocks.UnsupportedCallMessage(text) is not null)
        {
            return SessionControl();
        }

        if (PgExplain.IsExplain(text))
        {
            var start = PgWireSql.ExplainedStart(text, tokens);
            var inner = start < text.Length ? text[start..].Trim().TrimEnd(';').Trim() : string.Empty;
            if (ExplainAnalyzes(text, tokens) && inner.Length > 0)
            {
                var innerClassification = Classify(inner);
                return innerClassification with { Operation = $"EXPLAIN ANALYZE {innerClassification.Operation}" };
            }

            return new PgWireStatementClassification(
                "EXPLAIN",
                PgWireStatementCapabilities.Read,
                Permission.Read,
                DatabasePermission.Select,
                RequiresAdminRole: false);
        }

        var builder = new ClassificationBuilder();
        ClassifyPrimary(text, tokens, builder);

        ScanSideEffects(text, tokens, builder);
        ScanCatalogSources(text, builder);

        return builder.Build();
    }

    private static void ClassifyPrimary(string sql, List<PgToken> tokens, ClassificationBuilder builder)
    {
        var first = FirstWord(sql, tokens);
        if (first.Length == 0)
        {
            builder.AddAdmin("statement", Permission.SchemaModify, DatabasePermission.Admin);
            return;
        }

        if (first is "SELECT" or "WITH" or "VALUES" or "TABLE")
        {
            var command = PgWireSql.WriteCommand(sql);
            if (command is null)
            {
                builder.Add("SELECT", PgWireStatementCapabilities.Read, Permission.Read, DatabasePermission.Select);
                return;
            }

            if (command == "SELECT INTO")
            {
                builder.Add("SELECT INTO", PgWireStatementCapabilities.Ddl | PgWireStatementCapabilities.Write,
                    Permission.SchemaModify | Permission.Write,
                    DatabasePermission.CreateTable | DatabasePermission.Insert);
                return;
            }

            if (command.EndsWith("FOR UPDATE", StringComparison.OrdinalIgnoreCase))
            {
                // The locking scan adds the row-lock capability; the statement also reads.
                builder.Add("SELECT", PgWireStatementCapabilities.Read, Permission.Read, DatabasePermission.Select);
                return;
            }

            AddDml(command, builder);
            return;
        }

        if (first is "INSERT" or "UPDATE" or "DELETE" or "MERGE")
        {
            AddDml(first, builder);
            return;
        }

        if (first == "CREATE")
        {
            var second = tokens.Count > 1 && tokens[1].Kind == PgTokenKind.Word
                ? tokens[1].Text(sql).ToUpperInvariant()
                : string.Empty;
            if (second == "INDEX" || second == "UNIQUE")
            {
                builder.Add("CREATE INDEX", PgWireStatementCapabilities.Ddl, Permission.SchemaModify, DatabasePermission.CreateIndex);
            }
            else
            {
                builder.Add($"CREATE {second}".TrimEnd(), PgWireStatementCapabilities.Ddl, Permission.SchemaModify, DatabasePermission.CreateTable);
            }

            return;
        }

        if (first == "ALTER")
        {
            builder.Add("ALTER", PgWireStatementCapabilities.Ddl, Permission.SchemaModify, DatabasePermission.Alter);
            return;
        }

        if (first == "DROP")
        {
            builder.Add("DROP", PgWireStatementCapabilities.Ddl, Permission.SchemaModify, DatabasePermission.Drop);
            return;
        }

        if (first == "TRUNCATE")
        {
            builder.Add("TRUNCATE", PgWireStatementCapabilities.Ddl, Permission.SchemaModify, DatabasePermission.Drop);
            return;
        }

        if (first is "SET" or "RESET" or "SHOW" or "DISCARD" or "LISTEN" or "UNLISTEN" or "NOTIFY")
        {
            if (first == "SET" && IsRoleChange(tokens, sql))
            {
                builder.AddAdmin("SET ROLE", Permission.ManageUsers, DatabasePermission.Admin);
                return;
            }

            builder.Add("SESSION", PgWireStatementCapabilities.SessionControl, Permission.Read, DatabasePermission.Connect);
            return;
        }

        if (first == "PRAGMA")
        {
            if (tokens.Exists(token => IsSymbol(sql, token, '=')))
            {
                builder.Add("PRAGMA", PgWireStatementCapabilities.Write, Permission.Write, DatabasePermission.Update);
            }
            else
            {
                builder.Add("PRAGMA", PgWireStatementCapabilities.Read, Permission.Read, DatabasePermission.Select);
            }

            return;
        }

        if (first is "CALL" or "DO" or "EXECUTE")
        {
            builder.Add(first, PgWireStatementCapabilities.Write, Permission.Write, DatabasePermission.Execute);
            return;
        }

        if (AdminOnlyCommands.Contains(first))
        {
            builder.AddAdmin(first, Permission.SchemaModify, DatabasePermission.Admin);
            return;
        }

        builder.AddAdmin(first, Permission.SchemaModify, DatabasePermission.Admin);
    }

    private static void AddDml(string command, ClassificationBuilder builder)
    {
        switch (command.ToUpperInvariant())
        {
            case "INSERT":
                builder.Add("INSERT", PgWireStatementCapabilities.Write, Permission.Write, DatabasePermission.Insert);
                break;
            case "UPDATE":
                builder.Add("UPDATE", PgWireStatementCapabilities.Write, Permission.Write, DatabasePermission.Update);
                break;
            case "DELETE":
                builder.Add("DELETE", PgWireStatementCapabilities.Write, Permission.Write, DatabasePermission.Delete);
                break;
            case "MERGE":
                builder.Add("MERGE", PgWireStatementCapabilities.Write, Permission.Write,
                    DatabasePermission.Insert | DatabasePermission.Update | DatabasePermission.Delete);
                break;
            default:
                builder.AddAdmin(command, Permission.SchemaModify, DatabasePermission.Admin);
                break;
        }
    }

    private static void ScanSideEffects(string sql, List<PgToken> tokens, ClassificationBuilder builder)
    {
        _ = PgWireSql.RewriteWithOutcome(sql, out var rewrite);
        if (rewrite.LocksRows)
        {
            builder.Add("FOR LOCK", PgWireStatementCapabilities.RowLock, Permission.Write,
                DatabasePermission.Select | DatabasePermission.Update);
        }

        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            var name = TokenName(sql, token);
            if ((name.Equals("nextval", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals("setval", StringComparison.OrdinalIgnoreCase)) &&
                i + 1 < tokens.Count && IsSymbol(sql, tokens[i + 1], '('))
            {
                AddSequenceMutation(builder, name.ToUpperInvariant());
            }

            if (name.Equals("NEXT", StringComparison.OrdinalIgnoreCase) &&
                i + 2 < tokens.Count &&
                tokens[i + 1].Is(sql, "VALUE") &&
                tokens[i + 2].Is(sql, "FOR"))
            {
                AddSequenceMutation(builder, "NEXT VALUE FOR");
            }
        }
    }

    private static void AddSequenceMutation(ClassificationBuilder builder, string operation) =>
        builder.Add(operation, PgWireStatementCapabilities.SequenceMutation, Permission.Write, DatabasePermission.Execute);

    private static void ScanCatalogSources(string sql, ClassificationBuilder builder)
    {
        var sources = PgCatalogQuery.GetTableSources(sql);
        if (sources.Count == 0)
        {
            return;
        }

        if (sources.Any(PgCatalogService.IsCatalogSource))
        {
            builder.Add("CATALOG", PgWireStatementCapabilities.CatalogRead, Permission.SchemaRead, DatabasePermission.Select);
        }

        if (sources.Any(static source => AdminCatalogSources.Contains(source.Name)))
        {
            builder.Add("ADMIN CATALOG", PgWireStatementCapabilities.AdminCatalog, Permission.SchemaModify, DatabasePermission.Admin);
            builder.RequireAdmin();
        }
    }

    private static PgWireStatementClassification SessionControl() =>
        new("SESSION",
            PgWireStatementCapabilities.SessionControl,
            Permission.Read,
            DatabasePermission.Connect,
            RequiresAdminRole: false);

    private static bool IsRoleChange(List<PgToken> tokens, string sql)
    {
        var index = 1;
        if (index < tokens.Count && (tokens[index].Is(sql, "LOCAL") || tokens[index].Is(sql, "SESSION")))
        {
            // SET LOCAL ROLE ... / SET SESSION ROLE ...; SET SESSION AUTHORIZATION is checked below.
            if (tokens[index].Is(sql, "SESSION") && index + 1 < tokens.Count &&
                tokens[index + 1].Is(sql, "AUTHORIZATION"))
            {
                return true;
            }

            index++;
        }

        if (index < tokens.Count && tokens[index].Is(sql, "ROLE"))
        {
            return true;
        }

        return index + 1 < tokens.Count && tokens[index].Is(sql, "SESSION") && tokens[index + 1].Is(sql, "AUTHORIZATION");
    }

    private static bool ExplainAnalyzes(string sql, List<PgToken> tokens)
    {
        if (tokens.Count < 2)
        {
            return false;
        }

        var start = PgWireSql.ExplainedStart(sql, tokens);
        for (var i = 1; i < tokens.Count && tokens[i].Start < start; i++)
        {
            if (!tokens[i].Is(sql, "ANALYZE") && !tokens[i].Is(sql, "ANALYSE"))
            {
                continue;
            }

            var next = i + 1;
            var enabled = next >= tokens.Count || tokens[next].Start >= start ||
                !(tokens[next].Is(sql, "FALSE") || tokens[next].Is(sql, "OFF") ||
                  (tokens[next].Kind == PgTokenKind.Number && tokens[next].Text(sql) == "0"));
            if (enabled)
            {
                return true;
            }
        }

        return false;
    }

    private static string FirstWord(string sql, List<PgToken> tokens) =>
        tokens[0].Kind is PgTokenKind.Word ? tokens[0].Text(sql).ToUpperInvariant() : string.Empty;

    private static string TokenName(string sql, PgToken token)
    {
        if (token.Kind == PgTokenKind.Word)
        {
            return token.Text(sql);
        }

        if (token.Kind == PgTokenKind.QuotedName)
        {
            var text = token.Text(sql);
            return text.Length >= 2 ? text[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal) : text;
        }

        return string.Empty;
    }

    private static bool IsSymbol(string sql, PgToken token, char symbol) =>
        token.Kind == PgTokenKind.Symbol && sql[token.Start] == symbol;

    private static string TransactionOperation(PgTransactionCommand command) => command switch
    {
        PgTransactionCommand.Begin => "BEGIN",
        PgTransactionCommand.Commit => "COMMIT",
        PgTransactionCommand.Rollback => "ROLLBACK",
        _ => "SAVEPOINT",
    };

    private sealed class ClassificationBuilder
    {
        private string _operation = "statement";
        private PgWireStatementCapabilities _capabilities;
        private Permission _rolePermission;
        private DatabasePermission _databasePermission;
        private bool _requiresAdminRole;

        public void Add(
            string operation,
            PgWireStatementCapabilities capability,
            Permission rolePermission,
            DatabasePermission databasePermission)
        {
            if (_operation == "statement")
            {
                _operation = operation;
            }

            _capabilities |= capability;
            _rolePermission |= rolePermission;
            _databasePermission |= databasePermission;
        }

        public void AddAdmin(string operation, Permission rolePermission, DatabasePermission databasePermission)
        {
            Add(operation, PgWireStatementCapabilities.Write, rolePermission | Permission.SchemaModify, databasePermission | DatabasePermission.Admin);
            _requiresAdminRole = true;
        }

        public void RequireAdmin() => _requiresAdminRole = true;

        public PgWireStatementClassification Build() =>
            new(_operation, _capabilities, _rolePermission, _databasePermission, _requiresAdminRole);
    }
}
