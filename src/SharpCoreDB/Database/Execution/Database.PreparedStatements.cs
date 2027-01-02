// <copyright file="Database.PreparedStatements.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

// ✅ RELOCATED: Moved from root to Database/Execution/
// Original: SharpCoreDB/Database.PreparedStatements.cs
// New: SharpCoreDB/Database/Execution/Database.PreparedStatements.cs
// Date: December 2025

namespace SharpCoreDB;

using System.Text.Json;

/// <summary>
/// Database implementation - Prepared statements partial class.
/// Modern C# 15 with compiled query support for zero-parse execution.
/// 
/// Location: Database/Execution/Database.PreparedStatements.cs
/// Purpose: Prepared statement preparation and execution (sync + async)
/// Features: Compiled query plans, expression trees, 5-10x performance improvement
/// </summary>
public partial class Database
{
    /// <summary>
    /// Prepares a SQL statement for efficient repeated execution.
    /// For SELECT queries, compiles to expression trees for zero-parse execution.
    /// ✅ Task 2.2: Now enables compilation for parameterized queries!
    /// </summary>
    /// <param name="sql">The SQL statement to prepare.</param>
    /// <returns>A prepared statement instance.</returns>
    public DataStructures.PreparedStatement Prepare(string sql)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        sql = SqlStatementText.Normalize(sql);
        
        if (!_preparedPlans.TryGetValue(sql, out var plan))
        {
            var parts = SqlLiteralScanner.SplitStatement(sql);
            plan = new CachedQueryPlan(sql, parts);
            _preparedPlans[sql] = plan;
        }
        
        CompiledQueryPlan? compiledPlan = null;
        
        // ✅ Task 2.2: Enable compilation for BOTH parameterized AND non-parameterized queries!
        bool isSelectQuery = sql.Trim().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase);
        
        if (isSelectQuery)
        {
            try
            {
                // ✅ Task 2.2: Compile with parameter support.
                // Expression-tree compilation (Lambda.Compile) does not exist under Native AOT, and
                // QueryCompiler.Compile declares that with [RequiresDynamicCode]; the guard is what the AOT
                // analyzer needs to see, and where dynamic code is unsupported the non-compiled execution
                // path is used (which is Compile's own documented fallback).
                if (System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
                {
                    compiledPlan = QueryCompiler.Compile(sql);
                }
                
                if (compiledPlan != null)
                {
                    // ✅ Task 2.1: JIT Warmup - pre-compile expression tree delegates
                    if (compiledPlan.WhereFilter != null)
                    {
                        // Create dummy row for warmup
                        var dummyRow = new Dictionary<string, object>();
                        
                        // Warm up the WHERE filter (5-10 invocations for JIT)
                        for (int i = 0; i < 10; i++)
                        {
                            try
                            {
                                _ = compiledPlan.WhereFilter(dummyRow);
                            }
                            catch
                            {
                                // Warmup may fail on dummy data - that's OK
                                break;
                            }
                        }
                    }

                    // ✅ Task 2.1: Warmup projection function if present
                    if (compiledPlan.ProjectionFunc != null)
                    {
                        var dummyRow = new Dictionary<string, object>();
                        for (int i = 0; i < 5; i++)
                        {
                            try
                            {
                                _ = compiledPlan.ProjectionFunc(dummyRow);
                            }
                            catch
                            {
                                break;
                            }
                        }
                    }
                }
            }
            catch (Exception ex) // NOSONAR:S1481 - exception variable is used in #if DEBUG logging
            {
                // Compilation failed - fallback to normal execution
                #if DEBUG
                Console.WriteLine($"⚠️ Query compilation failed: {ex.Message}");
                #endif
                compiledPlan = null;
            }
        }
        
        return new DataStructures.PreparedStatement(sql, plan, compiledPlan);
    }

    /// <summary>
    /// Executes a prepared statement with parameters.
    /// </summary>
    /// <param name="stmt">The prepared statement.</param>
    /// <param name="parameters">The parameters to bind.</param>
    public void ExecutePrepared(DataStructures.PreparedStatement stmt, Dictionary<string, object?> parameters)
    {
        ArgumentNullException.ThrowIfNull(stmt);
        ArgumentNullException.ThrowIfNull(parameters);
        
        var parts = stmt.Plan.Parts;
        if (parts[0].Equals(SqlConstants.SELECT, StringComparison.OrdinalIgnoreCase))
        {
            var sqlParser = GetSharedSqlParser();
            sqlParser.Execute(stmt.Plan, parameters, null);
            return;
        }

        // ✅ UNIFIED: All DML goes through unified storage engine
        lock (_walLock)
        {
            var sqlParser = GetSharedSqlParser();
            sqlParser.Execute(stmt.Plan, parameters, null);
            
            if (!isReadOnly)
            {
                // Issue #1289: persist the schema only when the statement changed it, as ExecuteSQL does.
                // Rewriting meta.dat after every prepared INSERT reopened the truncate-then-write gap on
                // every row and cost a full metadata serialization per statement.
                if (IsSchemaChangingCommand(stmt.Sql))
                {
                    _schemaDirty = true;
                    ForceSave();
                    ApplyColumnarCompactionThresholdToTables();
                }
                else
                {
                    _metadataDirty = true;
                }
            }
        }
    }

    /// <summary>
    /// Executes a prepared statement asynchronously with parameters.
    /// ✅ UNIFIED: Uses IStorageEngine for all persistence
    /// </summary>
    public async Task ExecutePreparedAsync(DataStructures.PreparedStatement stmt, Dictionary<string, object?> parameters, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stmt);
        ArgumentNullException.ThrowIfNull(parameters);
        
        var parts = stmt.Plan.Parts;
        if (parts[0].Equals(SqlConstants.SELECT, StringComparison.OrdinalIgnoreCase))
        {
            await Task.Run(() =>
            {
                var sqlParser = GetSharedSqlParser();
                sqlParser.Execute(stmt.Plan, parameters, null);
            }, cancellationToken).ConfigureAwait(false);
            return;
        }

        // ✅ UNIFIED: All DML goes through the same unified path
        await Task.Run(() => ExecutePrepared(stmt, parameters), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Executes a prepared statement asynchronously with variable parameters.
    /// </summary>
    public async ValueTask<object> ExecutePreparedAsync(DataStructures.PreparedStatement stmt, params object[] parameters)
    {
        ArgumentNullException.ThrowIfNull(stmt);
        ArgumentNullException.ThrowIfNull(parameters);
        
        Dictionary<string, object?> paramDict = [];  // ✅ C# 15: collection expression
        for (int i = 0; i < parameters.Length; i++)
        {
            paramDict[i.ToString()] = parameters[i];
        }
        
        await ExecutePreparedAsync(stmt, paramDict);
        return new object();
    }
}
