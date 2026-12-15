using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LinqToDB;
using LinqToDB.Async;
using LinqToDB.Mapping;
using SharpCoreDB.Functional.Linq2DB;
using Xunit;

namespace SharpCoreDB.Functional.Linq2DB.Tests;

/// <summary>
/// A <see cref="long"/> property must hold every 64-bit value. linq2db's SQLite dialect declares it <c>INTEGER</c>,
/// which SharpCoreDB reads as a 32-bit column unless <c>UseSqliteIntegerAffinity</c> is set, so
/// <c>CreateTable&lt;T&gt;()</c> made a table that refused any <see cref="long"/> beyond the <see cref="int"/> range.
/// </summary>
public sealed class LongColumnTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"linq2db_long_{Guid.NewGuid():N}");

    [Table("long_values")]
    public sealed class LongRow
    {
        [PrimaryKey, Column("id")] public long Id { get; set; }
        [Column("big")] public long Big { get; set; }
        [Column("maybe"), Nullable] public long? Maybe { get; set; }
        [Column("small")] public int Small { get; set; }
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, true);
        }
        catch
        {
            // Best effort cleanup.
        }
    }

    private SharpCoreDBDataConnection Open(bool singleFile)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, singleFile ? $"db-{Guid.NewGuid():N}.scdb" : $"db-{Guid.NewGuid():N}");
        return new SharpCoreDBDataConnection($"Data Source={path}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateTable_LongColumns_HoldEvery64BitValue(bool singleFile)
    {
        await using var db = Open(singleFile);
        await db.CreateTableAsync<LongRow>();

        await db.InsertAsync(new LongRow { Id = long.MaxValue, Big = long.MinValue, Maybe = long.MaxValue - 1, Small = int.MaxValue });
        await db.InsertAsync(new LongRow { Id = 1, Big = 3_000_000_000L, Maybe = null, Small = int.MinValue });

        var high = await db.GetTable<LongRow>().SingleAsync(r => r.Id == long.MaxValue);
        Assert.Equal(long.MinValue, high.Big);
        Assert.Equal(long.MaxValue - 1, high.Maybe);
        Assert.Equal(int.MaxValue, high.Small);

        var low = await db.GetTable<LongRow>().SingleAsync(r => r.Big == 3_000_000_000L);
        Assert.Equal(1L, low.Id);
        Assert.Null(low.Maybe);
        Assert.Equal(int.MinValue, low.Small);
    }

    [Fact]
    public async Task CreateTable_DeclaresLongAsBigIntAndLeavesIntAsInteger()
    {
        await using var db = Open(singleFile: false);

        await db.CreateTableAsync<LongRow>();

        var lines = (db.LastQuery ?? string.Empty).Split('\n');
        string Line(string column) => Assert.Single(lines, l => l.TrimStart().StartsWith($"[{column}] ", StringComparison.Ordinal));
        Assert.Contains("BIGINT", Line("big"), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("BIGINT", Line("maybe"), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("BIGINT", Line("id"), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("BIGINT", Line("small"), StringComparison.OrdinalIgnoreCase);
    }
}
