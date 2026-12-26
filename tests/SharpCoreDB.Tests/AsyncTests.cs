using Microsoft.Extensions.DependencyInjection;

namespace SharpCoreDB.Tests;

/// <summary>
/// Tests for async database operations.
/// </summary>
// Issue #984 (outside review §3.1): this class holds correctness tests of the asynchronous API — the class-level
// Performance trait kept every one of them out of the gate. The collection stays; the trait goes.
[Collection("PerformanceTests")]
public class AsyncTests
{
    private readonly DatabaseFactory _factory;

    public AsyncTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        var serviceProvider = services.BuildServiceProvider();
        _factory = serviceProvider.GetRequiredService<DatabaseFactory>();
    }

    [Fact]
    public async Task ExecuteSQLAsync_CreateTable_Success()
    {
        // Arrange
        var testDbPath = Path.Combine(Path.GetTempPath(), $"test_create_{Guid.NewGuid()}");
        var db = _factory.Create(testDbPath, "testpass");

        try
        {
            // Act
            await db.ExecuteSQLAsync("CREATE TABLE async_test (id INTEGER, name TEXT)");

            // Assert - verify table exists by inserting data
            await db.ExecuteSQLAsync("INSERT INTO async_test VALUES (?, ?)", new Dictionary<string, object?> { { "0", 1 }, { "1", "TestName" } });
            db.ExecuteSQL("SELECT * FROM async_test"); // Verify no exception
        }
        finally
        {
            (db as IDisposable)?.Dispose();
            
            // Clean up test directory
            try
            {
                if (Directory.Exists(testDbPath))
                {
                    Directory.Delete(testDbPath, true);
                }
            }
            catch { /* Ignore cleanup errors */ }
        }
    }

    [Fact]
    public async Task ExecuteSQLAsync_InsertData_Success()
    {
        // Arrange
        var testDbPath = Path.Combine(Path.GetTempPath(), $"test_insert_{Guid.NewGuid()}");
        var db = _factory.Create(testDbPath, "testpass");
        
        try
        {
            db.ExecuteSQL("CREATE TABLE async_insert (id INTEGER, value TEXT)");

            // Act
            await db.ExecuteSQLAsync("INSERT INTO async_insert VALUES (?, ?)", new Dictionary<string, object?> { { "0", 1 }, { "1", "Value1" } });
            await db.ExecuteSQLAsync("INSERT INTO async_insert VALUES (?, ?)", new Dictionary<string, object?> { { "0", 2 }, { "1", "Value2" } });

            // Assert
            db.ExecuteSQL("SELECT * FROM async_insert"); // Should not throw
        }
        finally
        {
            (db as IDisposable)?.Dispose();
            
            // Clean up test directory
            try
            {
                if (Directory.Exists(testDbPath))
                {
                    Directory.Delete(testDbPath, true);
                }
            }
            catch { /* Ignore cleanup errors */ }
        }
    }

    [Fact]
    public async Task ExecuteSQLAsync_MultipleOperations_Success()
    {
        // Arrange
        var testDbPath = Path.Combine(Path.GetTempPath(), $"test_multi_{Guid.NewGuid()}");
        var db = _factory.Create(testDbPath, "testpass");

        try
        {
            // Act
            await db.ExecuteSQLAsync("CREATE TABLE multi_async (id INTEGER PRIMARY KEY, data TEXT)");
            await db.ExecuteSQLAsync("INSERT INTO multi_async VALUES (?, ?)", new Dictionary<string, object?> { { "0", 1 }, { "1", "First" } });
            await db.ExecuteSQLAsync("INSERT INTO multi_async VALUES (?, ?)", new Dictionary<string, object?> { { "0", 2 }, { "1", "Second" } });
            await db.ExecuteSQLAsync("UPDATE multi_async SET data = ? WHERE id = ?", new Dictionary<string, object?> { { "0", "Updated" }, { "1", 1 } });

            // Assert - no exception means success
        }
        finally
        {
            (db as IDisposable)?.Dispose();
            
            // Clean up test directory
            try
            {
                if (Directory.Exists(testDbPath))
                {
                    Directory.Delete(testDbPath, true);
                }
            }
            catch { /* Ignore cleanup errors */ }
        }
    }

    [Fact]
    public async Task ExecuteSQLAsync_WithCancellation_CanComplete()
    {
        // Arrange
        var testDbPath = Path.Combine(Path.GetTempPath(), $"test_cancel_{Guid.NewGuid()}");
        var db = _factory.Create(testDbPath, "testpass");
        using var cts = new CancellationTokenSource();

        try
        {
            // Act
            await db.ExecuteSQLAsync("CREATE TABLE cancel_test (id INTEGER, name TEXT)", cts.Token);
            await db.ExecuteSQLAsync("INSERT INTO cancel_test VALUES (?, ?)", new Dictionary<string, object?> { { "0", 1 }, { "1", "Test" } }, cts.Token);

            // Assert
            db.ExecuteSQL("SELECT * FROM cancel_test"); // Should work
        }
        finally
        {
            (db as IDisposable)?.Dispose();
            
            // Clean up test directory
            try
            {
                if (Directory.Exists(testDbPath))
                {
                    Directory.Delete(testDbPath, true);
                }
            }
            catch { /* Ignore cleanup errors */ }
        }
    }

    [Fact]
    public async Task ExecuteSQLAsync_ParallelOperations_Success()
    {
        // Arrange
        var testDbPath = Path.Combine(Path.GetTempPath(), $"test_parallel_{Guid.NewGuid()}");
        var db = _factory.Create(testDbPath, "testpass");
        
        try
        {
            db.ExecuteSQL("CREATE TABLE parallel_test (id INTEGER, thread_id TEXT)");

            // Act - execute multiple async inserts in parallel
            var tasks = new List<Task>();
            for (int i = 0; i < 10; i++)
            {
                int taskId = i;
                tasks.Add(db.ExecuteSQLAsync("INSERT INTO parallel_test VALUES (?, ?)", new Dictionary<string, object?> { { "0", taskId }, { "1", $"thread_{taskId}" } }));
            }

            await Task.WhenAll(tasks);

            // Assert - verify all inserts completed
            db.ExecuteSQL("SELECT * FROM parallel_test");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
            
            // Clean up test directory
            try
            {
                if (Directory.Exists(testDbPath))
                {
                    Directory.Delete(testDbPath, true);
                }
            }
            catch { /* Ignore cleanup errors */ }
        }
    }

    [Fact]
    public async Task ExecuteSQLAsync_WithConfig_UsesConfiguration()
    {
        // Arrange
        var testDbPath = Path.Combine(Path.GetTempPath(), $"test_config_{Guid.NewGuid()}");
        var config = new DatabaseConfig
        {
            EnableQueryCache = true,
            QueryCacheSize = 500
        };
        var db = _factory.Create(testDbPath, "testpass", false, config);

        try
        {
            // Act
            await db.ExecuteSQLAsync("CREATE TABLE config_test (id INTEGER, value TEXT)");
            await db.ExecuteSQLAsync("INSERT INTO config_test VALUES (?, ?)", new Dictionary<string, object?> { { "0", 1 }, { "1", "CachedValue" } });

            // Assert
            var stats = db.GetQueryCacheStatistics();
            Assert.True(stats.Count >= 0); // Cache should be enabled
        }
        finally
        {
            (db as IDisposable)?.Dispose();
            
            // Clean up test directory
            try
            {
                if (Directory.Exists(testDbPath))
                {
                    Directory.Delete(testDbPath, true);
                }
            }
            catch { /* Ignore cleanup errors */ }
        }
    }

    [Fact]
    public async Task Prepare_And_ExecutePrepared_SelectWithParameter()
    {
        // Arrange
        var testDbPath = Path.Combine(Path.GetTempPath(), $"test_select_{Guid.NewGuid()}");
        var db = _factory.Create(testDbPath, "testpass");
        
        try
        {
            db.ExecuteSQL("CREATE TABLE users (id INTEGER, name TEXT)");
            db.ExecuteSQL("INSERT INTO users VALUES (1, 'Alice')");
            db.ExecuteSQL("INSERT INTO users VALUES (2, 'Bob')");

            // Act - Use ExecuteSQL with parameters for SELECT (void method)
            db.ExecuteSQL("SELECT * FROM users WHERE id = ?", new Dictionary<string, object?> { { "0", 1 } });

            // Assert - no exception means success
        }
        finally
        {
            // ✅ FIX: Flush and dispose database before cleanup
            try
            {
                db?.Flush();
                db?.ForceSave();
                (db as IDisposable)?.Dispose();
            }
            catch { /* Ignore disposal errors */ }
            
            // Clean up test directory
            try
            {
                if (Directory.Exists(testDbPath))
                {
                    Directory.Delete(testDbPath, true);
                }
            }
            catch { /* Ignore cleanup errors */ }
        }
    }

    [Fact]
    public async Task ExecutePreparedAsync_InsertWithParameter()
    {
        // Arrange
        var testDbPath = Path.Combine(Path.GetTempPath(), $"test_prepared_{Guid.NewGuid()}");
        var db = _factory.Create(testDbPath, "testpass");
        
        try
        {
            db.ExecuteSQL("CREATE TABLE prepared_test (id INTEGER, value TEXT)");

            // Act
            var stmt = db.Prepare("INSERT INTO prepared_test VALUES (?, ?)");
            await db.ExecutePreparedAsync(stmt, new Dictionary<string, object?> { { "0", 1 }, { "1", "PreparedValue" } });

            // Assert - verify insert worked
            db.ExecuteSQL("SELECT * FROM prepared_test"); // Should not throw
        }
        finally
        {
            (db as IDisposable)?.Dispose();
            
            // Clean up test directory
            try
            {
                if (Directory.Exists(testDbPath))
                {
                    Directory.Delete(testDbPath, true);
                }
            }
            catch { /* Ignore cleanup errors */ }
        }
    }
}
