using MongoDB.Bson;
using MongoDB.Driver;

namespace Meshmakers.Octo.Backend.Jobs.IndexUpgrade;

/// <summary>The paging indexes of one collection, by the shape of their keys.</summary>
/// <param name="CollectionName">The collection</param>
/// <param name="Legacy">Its indexes in the legacy shape</param>
/// <param name="UpgradedCount">How many of its indexes are in the upgraded shape</param>
public sealed record CollectionPagingIndexes(string CollectionName, IReadOnlyList<LegacyIndex> Legacy, int UpgradedCount);

/// <summary>
///     Lists the CK Ascending indexes of a tenant database that are still in the legacy shape (AB#9118), by their keys
///     (<see cref="LegacyIndexShape" />). Read-only: <c>listCollections</c> and <c>listIndexes</c>.
/// </summary>
public interface ITenantIndexInspector
{
    /// <summary>
    ///     The legacy indexes of <paramref name="databaseName" />, of every collection or only of
    ///     <paramref name="collectionNames" />; empty when all are upgraded.
    /// </summary>
    Task<IReadOnlyList<LegacyIndex>> FindLegacyIndexesAsync(string databaseName,
        IReadOnlyCollection<string>? collectionNames = null, CancellationToken cancellationToken = default);

    /// <summary>
    ///     The indexes (name and keys) of one collection; indexes without a collation come first, so a key match finds the
    ///     engine's index before a hand-made one with a collation. (On a collection with a default collation every index
    ///     carries one, so they are not left out.)
    /// </summary>
    Task<IReadOnlyList<(string Name, IReadOnlyList<string> Keys)>> ListIndexesAsync(string databaseName,
        string collectionName, CancellationToken cancellationToken = default);

    /// <summary>
    ///     The paging indexes of every collection of <paramref name="databaseName" /> that has at least one, legacy or
    ///     upgraded, ordered by collection name.
    /// </summary>
    Task<IReadOnlyList<CollectionPagingIndexes>> GetPagingIndexesAsync(string databaseName,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc />
internal sealed class TenantIndexInspector(IIndexUpgradeMongoClient client) : ITenantIndexInspector
{
    public async Task<IReadOnlyList<LegacyIndex>> FindLegacyIndexesAsync(string databaseName,
        IReadOnlyCollection<string>? collectionNames = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);
        return (await ReadAsync(databaseName, collectionNames, cancellationToken)).SelectMany(c => c.Legacy).ToList();
    }

    public async Task<IReadOnlyList<CollectionPagingIndexes>> GetPagingIndexesAsync(string databaseName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);
        return (await ReadAsync(databaseName, null, cancellationToken))
            .Where(c => c.Legacy.Count > 0 || c.UpgradedCount > 0).ToList();
    }

    private async Task<List<CollectionPagingIndexes>> ReadAsync(string databaseName,
        IReadOnlyCollection<string>? collectionNames, CancellationToken cancellationToken)
    {
        var database = client.GetDatabase(databaseName);
        var names = collectionNames?.ToList() ?? await ListCollectionNamesAsync(database, cancellationToken);
        var result = new List<CollectionPagingIndexes>();
        foreach (var collectionName in names.Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var indexes = await ListIndexDocumentsAsync(database, collectionName, cancellationToken);
            result.Add(new CollectionPagingIndexes(collectionName,
                indexes.Where(LegacyIndexShape.IsLegacy)
                    .Select(i => new LegacyIndex(collectionName, i["name"].AsString, LegacyIndexShape.KeysOf(i))).ToList(),
                indexes.Count(LegacyIndexShape.IsUpgraded)));
        }

        return result;
    }

    public async Task<IReadOnlyList<(string Name, IReadOnlyList<string> Keys)>> ListIndexesAsync(string databaseName,
        string collectionName, CancellationToken cancellationToken = default)
    {
        var indexes = await ListIndexDocumentsAsync(client.GetDatabase(databaseName), collectionName, cancellationToken);
        return indexes.OrderBy(i => i.Contains("collation") ? 1 : 0)
            .Select(i => (i["name"].AsString, LegacyIndexShape.KeysOf(i))).ToList();
    }

    private static async Task<List<string>> ListCollectionNamesAsync(IMongoDatabase database,
        CancellationToken cancellationToken)
    {
        var collectionNames = new List<string>();
        using (var cursor = await database.ListCollectionsAsync(
                   new ListCollectionsOptions { Filter = new BsonDocument("type", "collection") }, cancellationToken))
        {
            foreach (var collection in await cursor.ToListAsync(cancellationToken))
            {
                var name = collection["name"].AsString;
                if (!name.StartsWith("system.", StringComparison.Ordinal))
                {
                    collectionNames.Add(name);
                }
            }
        }

        return collectionNames;
    }

    private static async Task<List<BsonDocument>> ListIndexDocumentsAsync(IMongoDatabase database,
        string collectionName, CancellationToken cancellationToken)
    {
        try
        {
            using var cursor = await database.GetCollection<BsonDocument>(collectionName).Indexes
                .ListAsync(cancellationToken);
            return await cursor.ToListAsync(cancellationToken);
        }
        catch (MongoCommandException e) when (e.CodeName == "NamespaceNotFound")
        {
            // Dropped between listCollections and listIndexes.
            return [];
        }
    }
}
