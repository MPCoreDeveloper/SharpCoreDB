// <copyright file="DdlWhitespaceIssue1166Tests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;

namespace SharpCoreDB.Tests.Storage;

/// <summary>
/// Issue #1166: <c>CREATE  TABLE</c>, <c>CREATE\nTABLE</c> and <c>CREATE\tTABLE</c> were not routed to the
/// single-file DDL path, which then reached the DML-only parser and threw
/// <see cref="ArgumentNullException"/> (<c>_tableFactory</c>). SQLite treats every whitespace spelling as the same DDL.
/// </summary>
public sealed class DdlWhitespaceIssue1166Tests : IDisposable
{
    private const string Password = "Chaos-Test-Password-2026!";

    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb_issue1166_{Guid.NewGuid():N}");

    public DdlWhitespaceIssue1166Tests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of the temp directory.
        }
    }

    public static TheoryData<string, string> CreateTableWhitespaceVariants => new()
    {
        { "single space", "CREATE TABLE {0} (id INTEGER PRIMARY KEY, v TEXT)" },
        { "double space", "CREATE  TABLE {0} (id INTEGER PRIMARY KEY, v TEXT)" },
        { "newline", "CREATE\nTABLE {0} (id INTEGER PRIMARY KEY, v TEXT)" },
        { "crlf", "CREATE\r\nTABLE {0} (id INTEGER PRIMARY KEY, v TEXT)" },
        { "tab", "CREATE\tTABLE {0} (id INTEGER PRIMARY KEY, v TEXT)" },
        { "mixed case and whitespace", "  create\n\tTable {0} (id INTEGER PRIMARY KEY, v TEXT)" },
        { "if not exists spaced", "CREATE  TABLE  IF  NOT  EXISTS {0} (id INTEGER PRIMARY KEY, v TEXT)" },
    };

    [Theory]
    [MemberData(nameof(CreateTableWhitespaceVariants))]
    public async Task CreateTable_AnyWhitespaceBetweenCreateAndTable_CreatesAndUsesTheTable(string variant, string template)
    {
        Assert.NotEmpty(variant);
        foreach (var mode in new[] { "directory", "single-file-plaintext", "single-file-encrypted" })
        {
            var path = PathFor(mode, Guid.NewGuid().ToString("N"));
            var db = Open(mode, path);
            try
            {
                db.ExecuteSQL(string.Format(CultureInfo.InvariantCulture, template, "t"));

                db.ExecuteSQL("INSERT INTO t (id, v) VALUES (1, 'ok')");
                var row = Assert.Single(db.ExecuteQuery("SELECT id, v FROM t"));
                Assert.Equal(1, Convert.ToInt32(row["id"], CultureInfo.InvariantCulture));
                Assert.Equal("ok", row["v"]);
            }
            finally
            {
                await db.DisposeAsync();
            }

            var reopened = Open(mode, path);
            try
            {
                var row = Assert.Single(reopened.ExecuteQuery("SELECT id, v FROM t"));
                Assert.Equal(1, Convert.ToInt32(row["id"], CultureInfo.InvariantCulture));
                Assert.Equal("ok", row["v"]);
            }
            finally
            {
                await reopened.DisposeAsync();
            }
        }
    }

    [Theory]
    [InlineData("single-file-plaintext")]
    [InlineData("single-file-encrypted")]
    public async Task ReporterSequence_DoubleSpaceNewlineAndTab_AllCreateAndConnectionRemainsUsable(string mode)
    {
        var db = Open(mode);
        try
        {
            db.ExecuteSQL("CREATE TABLE control_t (id INTEGER PRIMARY KEY, v TEXT)");
            db.ExecuteSQL("CREATE  TABLE t_double (id INTEGER PRIMARY KEY, v TEXT)");
            db.ExecuteSQL("CREATE\nTABLE t_newline (id INTEGER PRIMARY KEY, v TEXT)");
            db.ExecuteSQL("CREATE\tTABLE t_tab (id INTEGER PRIMARY KEY, v TEXT)");
            db.ExecuteSQL("INSERT INTO control_t (id, v) VALUES (1, 'ok')");

            var row = Assert.Single(db.ExecuteQuery("SELECT id, v FROM control_t ORDER BY id"));
            Assert.Equal(1, Convert.ToInt32(row["id"], CultureInfo.InvariantCulture));
            Assert.Equal("ok", row["v"]);

            foreach (var table in new[] { "t_double", "t_newline", "t_tab" })
            {
                db.ExecuteSQL($"INSERT INTO {table} (id, v) VALUES (1, 'ok')");
                Assert.Single(db.ExecuteQuery($"SELECT id, v FROM {table}"));
            }
        }
        finally
        {
            await db.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file-plaintext")]
    [InlineData("single-file-encrypted")]
    public async Task SiblingDdlStatements_WhitespaceBetweenKeywords_AreRouted(string mode)
    {
        var db = Open(mode);
        try
        {
            db.ExecuteSQL("CREATE  TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
            db.ExecuteSQL("ALTER  TABLE t ADD COLUMN extra TEXT");
            db.ExecuteSQL("CREATE  INDEX idx_t_v ON t (v)");
            db.ExecuteSQL("CREATE\tVIEW v_t AS SELECT id, v FROM t");
            db.ExecuteSQL("CREATE  TABLE  IF  NOT  EXISTS t (id INTEGER PRIMARY KEY, v TEXT)");
            db.ExecuteSQL("INSERT INTO t (id, v) VALUES (1, 'ok')");

            var viewRow = Assert.Single(db.ExecuteQuery("SELECT id, v FROM v_t"));
            Assert.Equal("ok", viewRow["v"]);

            db.ExecuteSQL("DROP  VIEW v_t");
            db.ExecuteSQL("DROP\tTABLE t");
            Assert.Empty(db.ExecuteQuery("SELECT name FROM sqlite_master WHERE type = 'table' AND name = 't'"));
        }
        finally
        {
            await db.DisposeAsync();
        }
    }

    private string PathFor(string mode, string suffix) =>
        Path.Combine(_root, $"db_{suffix}" + (mode == "directory" ? string.Empty : ".scdb"));

    private IDatabase Open(string mode, string? path = null)
    {
        path ??= PathFor(mode, Guid.NewGuid().ToString("N"));
        if (mode == "single-file-plaintext")
        {
            var options = DatabaseOptions.CreateSingleFileDefault();
            options.DatabaseConfig = new DatabaseConfig { NoEncryptMode = true, EnableAtRestRecordEncryption = false };
            options.AllowPlaintextFileWithPassword = true;
            return _factory.CreateWithOptions(path, Password, options);
        }

        return _factory.Create(path, Password);
    }
}
