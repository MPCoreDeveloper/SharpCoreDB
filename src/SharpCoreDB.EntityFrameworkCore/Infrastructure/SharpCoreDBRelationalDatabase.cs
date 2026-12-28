using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Update;

namespace SharpCoreDB.EntityFrameworkCore.Infrastructure;

/// <summary>
/// The database implementation for SharpCoreDB kept for callers that resolve this type by name. Nothing in the
/// provider instantiates it: <see cref="SharpCoreDBDatabaseProvider"/> is the one EF Core resolves, and this class
/// carried its own copy of the same SaveChanges pipeline (the INSERT/UPDATE/DELETE builder duplicated the provider's
/// line for line — issue #1082's Sonar gate measured that copy as the PR's duplicated new lines). It now forwards
/// every call to a <see cref="SharpCoreDBDatabaseProvider"/> over the same connection, so the two cannot drift apart.
/// </summary>
public class SharpCoreDBRelationalDatabase : RelationalDatabase
{
    private readonly SharpCoreDBDatabaseProvider _provider;

    public SharpCoreDBRelationalDatabase(
        DatabaseDependencies dependencies,
        RelationalDatabaseDependencies relationalDependencies,
        IRelationalConnection connection)
        : base(dependencies, relationalDependencies)
    {
        _provider = new SharpCoreDBDatabaseProvider(dependencies, relationalDependencies, connection);
    }

    public override int SaveChanges(IList<IUpdateEntry> entries) => _provider.SaveChanges(entries);

    public override Task<int> SaveChangesAsync(IList<IUpdateEntry> entries, CancellationToken cancellationToken = default)
        => _provider.SaveChangesAsync(entries, cancellationToken);

    // internal (not private) so SqlValueFormattingTests can pin the literal contract through this type as well.
    internal static string FormatSqlValue(object? value) => SharpCoreDBDatabaseProvider.FormatSqlValue(value);
}
