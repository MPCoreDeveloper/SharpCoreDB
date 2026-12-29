// <copyright file="PgWireStatementClassifierTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using SharpCoreDB.Server.Core;
using SharpCoreDB.Server.Core.Security;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>Pure classification tests for PostgreSQL-wire statement authorization.</summary>
public sealed class PgWireStatementClassifierTests
{
    [Fact]
    public void Classify_PlainSelect_RequiresReadAndSelect()
    {
        var result = PgWireStatementClassifier.Classify("SELECT id FROM notes");

        Assert.False(result.RequiresAdminRole);
        Assert.True(result.Capabilities.HasFlag(PgWireStatementCapabilities.Read));
        Assert.True((result.RequiredRolePermission & Permission.Read) == Permission.Read);
        Assert.Equal(DatabasePermission.Select, result.RequiredDatabasePermission);
    }

    [Theory]
    [InlineData("INSERT INTO notes VALUES (1)", DatabasePermission.Insert)]
    [InlineData("UPDATE notes SET id = 2", DatabasePermission.Update)]
    [InlineData("DELETE FROM notes WHERE id = 1", DatabasePermission.Delete)]
    public void Classify_Dml_RequiresWritePermission(string sql, DatabasePermission expected)
    {
        var result = PgWireStatementClassifier.Classify(sql);

        Assert.True(result.Capabilities.HasFlag(PgWireStatementCapabilities.Write));
        Assert.True((result.RequiredRolePermission & Permission.Write) == Permission.Write);
        Assert.True((result.RequiredDatabasePermission & expected) == expected);
    }

    [Fact]
    public void Classify_DataModifyingCte_IsWrite()
    {
        var result = PgWireStatementClassifier.Classify("WITH changed AS (UPDATE notes SET id = 2 RETURNING id) SELECT * FROM changed");

        Assert.True(result.Capabilities.HasFlag(PgWireStatementCapabilities.Write));
        Assert.True((result.RequiredDatabasePermission & DatabasePermission.Update) == DatabasePermission.Update);
    }

    [Fact]
    public void Classify_CreatePolicy_RequiresAdmin()
    {
        var result = PgWireStatementClassifier.Classify("CREATE POLICY p ON notes USING (tenant = current_tenant())");

        Assert.True(result.RequiresAdminRole);
        Assert.True(result.Capabilities.HasFlag(PgWireStatementCapabilities.PolicyAdmin));
        Assert.Equal(DatabasePermission.Admin, result.RequiredDatabasePermission);
    }

    [Fact]
    public void Classify_SelectForUpdate_IsRowLockingWrite()
    {
        var result = PgWireStatementClassifier.Classify("SELECT id FROM notes FOR UPDATE SKIP LOCKED");

        Assert.True(result.Capabilities.HasFlag(PgWireStatementCapabilities.RowLock));
        Assert.True((result.RequiredRolePermission & Permission.Write) == Permission.Write);
        Assert.True((result.RequiredDatabasePermission & DatabasePermission.Update) == DatabasePermission.Update);
    }

    [Theory]
    [InlineData("SELECT nextval('s')")]
    [InlineData("SELECT setval('s', 10, false)")]
    [InlineData("SELECT 1 + nextval('s')")]
    public void Classify_SequenceMutation_IsWriteWithExecuteGrant(string sql)
    {
        var result = PgWireStatementClassifier.Classify(sql);

        Assert.True(result.Capabilities.HasFlag(PgWireStatementCapabilities.SequenceMutation));
        Assert.True((result.RequiredRolePermission & Permission.Write) == Permission.Write);
        Assert.True((result.RequiredDatabasePermission & DatabasePermission.Execute) == DatabasePermission.Execute);
    }

    [Fact]
    public void Classify_SequenceNameInLiteralOrComment_IsNotSequenceMutation()
    {
        var result = PgWireStatementClassifier.Classify(
            "SELECT 'nextval(''s'')' AS label /* setval('s', 10) */ FROM notes");

        Assert.False(result.Capabilities.HasFlag(PgWireStatementCapabilities.SequenceMutation));
    }

    [Fact]
    public void Classify_SelectInto_RequiresSchemaAndInsert()
    {
        var result = PgWireStatementClassifier.Classify("SELECT id INTO copied FROM notes");

        Assert.True(result.Capabilities.HasFlag(PgWireStatementCapabilities.Ddl));
        Assert.True(result.Capabilities.HasFlag(PgWireStatementCapabilities.Write));
        Assert.True((result.RequiredRolePermission & Permission.SchemaModify) == Permission.SchemaModify);
        Assert.True((result.RequiredDatabasePermission & DatabasePermission.CreateTable) == DatabasePermission.CreateTable);
    }

    [Fact]
    public void Classify_ExplainAnalyzeInheritsInnerWrite()
    {
        var result = PgWireStatementClassifier.Classify("EXPLAIN ANALYZE UPDATE notes SET id = 2");

        Assert.True(result.Capabilities.HasFlag(PgWireStatementCapabilities.Write));
        Assert.Contains("UPDATE", result.Operation);
    }

    [Fact]
    public void Classify_TransactionControl_IsAllowedWithConnectButNotWrite()
    {
        var result = PgWireStatementClassifier.Classify("BEGIN READ WRITE");

        Assert.True(result.Capabilities.HasFlag(PgWireStatementCapabilities.TransactionControl));
        Assert.False(result.Capabilities.HasFlag(PgWireStatementCapabilities.Write));
        Assert.Equal(Permission.Read, result.RequiredRolePermission);
        Assert.Equal(DatabasePermission.Connect, result.RequiredDatabasePermission);
    }

    [Fact]
    public void Classify_UnknownStatement_FailsClosedAsAdmin()
    {
        var result = PgWireStatementClassifier.Classify("VACUUM notes");

        Assert.True(result.RequiresAdminRole);
        Assert.True((result.RequiredDatabasePermission & DatabasePermission.Admin) == DatabasePermission.Admin);
    }

    [Theory]
    [InlineData("SET ROLE admin")]
    [InlineData("SET LOCAL ROLE admin")]
    [InlineData("SET SESSION AUTHORIZATION admin")]
    public void Classify_RoleChange_RequiresAdmin(string sql)
    {
        var result = PgWireStatementClassifier.Classify(sql);

        Assert.True(result.RequiresAdminRole);
    }

    [Fact]
    public void Classify_AdminCatalog_RequiresAdmin()
    {
        var result = PgWireStatementClassifier.Classify("SELECT * FROM pg_catalog.pg_authid");

        Assert.True(result.RequiresAdminRole, result.ToString());
        Assert.True(result.Capabilities.HasFlag(PgWireStatementCapabilities.AdminCatalog), result.ToString());
    }
}
