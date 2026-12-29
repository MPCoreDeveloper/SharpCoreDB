// <copyright file="ITableContractConvergenceTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Storage;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;

/// <summary>
/// Epic #989, step 5 (issue #1101): shared engine paths talk to <see cref="ITable"/> instead of downcasting to
/// <c>SingleFileTable</c>. The defaults keep test doubles and third-party tables working, while the concrete
/// layouts override the members that drive their storage; both behave identically through the contract.
/// </summary>
public sealed class ITableContractConvergenceTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb_itabled_contract_{Guid.NewGuid():N}");

    public ITableContractConvergenceTests()
    {
        Directory.CreateDirectory(_root);
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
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
            // best-effort cleanup
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ITable_ConflictAndTransactionMembers_WorkOnBothLayouts(bool singleFile)
    {
        var path = Path.Combine(_root, singleFile ? "db.scdb" : "db");
        var db = singleFile
            ? _factory.CreateWithOptions(path, "pw", DatabaseOptions.CreateSingleFileDefault())
            : _factory.Create(path, "pw");
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT UNIQUE)");
            db.ExecuteSQL("INSERT INTO t (id, name) VALUES (1, 'a')");
            Assert.True(db.TryGetTable("t", out var table));

            Assert.Equal(singleFile, table.UsesSingleFileStorage);
            Assert.True(table.CanUseBatchedInsert);
            Assert.Equal(singleFile, table.MaterializeStructRows(null) is not null);

            var duplicate = new Dictionary<string, object> { ["id"] = 1, ["name"] = "b" };
            var duplicateUnique = new Dictionary<string, object> { ["id"] = 2, ["name"] = "a" };
            var fresh = new Dictionary<string, object> { ["id"] = 3, ["name"] = "c" };

            Assert.True(table.InsertWouldConflict(duplicate));
            Assert.True(table.InsertWouldConflict(duplicateUnique));
            Assert.False(table.InsertWouldConflict(fresh));
            Assert.Equal(1, Convert.ToInt64(table.FindConflictingKey(duplicate)));
            Assert.Equal(1, Convert.ToInt64(table.FindConflictingKey(duplicateUnique)));

            Assert.Equal(1, table.DeleteRowsConflictingWithInsert(duplicate));
            Assert.Equal(0, db.ExecuteQuery("SELECT id FROM t WHERE id = 1").Count);

            db.BeginBatchUpdate();
            Assert.Equal(singleFile, table.IsInTransaction);
            db.CancelBatchUpdate();
            Assert.False(table.IsInTransaction);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }
}
