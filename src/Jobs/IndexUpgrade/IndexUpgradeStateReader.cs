using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Backend.Jobs.IndexUpgrade;

/// <summary>The paging indexes of one collection for an operator.</summary>
/// <param name="CollectionName">The collection</param>
/// <param name="LegacyCount">Indexes in the legacy shape</param>
/// <param name="UpgradedCount">Indexes in the upgraded shape</param>
/// <param name="Category">
///     Why legacy indexes are left (<see cref="LegacyIndexCategory" />); null when there are none, and also when the CK
///     metadata could not be read (<see cref="IndexUpgradeTenantState.Classified" /> is then false)
/// </param>
/// <param name="ModelId">The model that is not Available (<see cref="LegacyIndexCategory.ModelNotAvailable" />)</param>
public sealed record IndexUpgradeCollectionState(string CollectionName, int LegacyCount, int UpgradedCount,
    LegacyIndexCategory? Category, string? ModelId);

/// <summary>The state of the paging index upgrade of one tenant.</summary>
/// <param name="Collections">The collections with paging indexes, ordered by name</param>
/// <param name="Classified">False when the CK metadata that tells the categories could not be read</param>
/// <param name="LastRun">The last run, null when there was none</param>
/// <param name="ActiveJob">The pending or running job, null when there is none</param>
public sealed record IndexUpgradeTenantState(IReadOnlyList<IndexUpgradeCollectionState> Collections, bool Classified,
    IndexUpgradeRunRecord? LastRun, IndexUpgradeActiveJob? ActiveJob);

/// <summary>Reads the state of the paging index upgrade of a tenant. Never writes.</summary>
public interface IIndexUpgradeStateReader
{
    /// <summary>The state of <paramref name="tenantId" />, null when the tenant does not exist.</summary>
    Task<IndexUpgradeTenantState?> ReadAsync(string tenantId, CancellationToken cancellationToken = default);

    /// <summary>True when <paramref name="tenantId" /> is the system tenant or a registered tenant.</summary>
    Task<bool> ExistsAsync(string tenantId);
}

/// <inheritdoc />
public class IndexUpgradeStateReader(
    ISystemContext systemContext,
    ITenantIndexInspector inspector,
    ICkCollectionRootReader collectionRoots,
    IIndexUpgradeCoordination coordination,
    IIndexUpgradeRunStore runStore,
    ILogger<IndexUpgradeStateReader> logger) : IIndexUpgradeStateReader
{
    /// <inheritdoc />
    public async Task<IndexUpgradeTenantState?> ReadAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        if (await FindDatabaseAsync(tenantId) is not { } databaseName)
        {
            return null;
        }

        // The job first: a run that ends during the reads then shows as running with its indexes upgraded, never as a
        // tenant with legacy indexes and no job although a job is there.
        var activeJob = coordination.GetActiveJob(tenantId);
        var collections = await inspector.GetPagingIndexesAsync(databaseName, cancellationToken);
        var legacy = collections.SelectMany(c => c.Legacy).ToList();
        var classification = legacy.Count == 0
            ? null
            : await TryClassifyAsync(databaseName, legacy, cancellationToken);
        var lastRun = await runStore.GetAsync(tenantId, cancellationToken);
        return new IndexUpgradeTenantState(collections.Select(c => Describe(c, classification)).ToList(),
            legacy.Count == 0 || classification != null, lastRun, activeJob);
    }

    /// <inheritdoc />
    public async Task<bool> ExistsAsync(string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        return await FindDatabaseAsync(tenantId) != null;
    }

    /// <summary>
    ///     The database of the tenant from the system registry, null when the tenant is not registered. Never through
    ///     <see cref="ISystemContext.TryFindTenantContextAsync" />: that call writes into the tenant (CK model imports,
    ///     ownership marker) and so also creates a missing database.
    /// </summary>
    private async Task<string?> FindDatabaseAsync(string tenantId)
    {
        if (string.Equals(tenantId, systemContext.TenantId, StringComparison.OrdinalIgnoreCase))
        {
            return systemContext.DatabaseName;
        }

        using var adminSession = await systemContext.GetAdminSessionAsync();
        var tenants = await systemContext.GetAllTenantsAsync(adminSession);
        return tenants.Items
            .FirstOrDefault(t => string.Equals(t.TenantId, tenantId, StringComparison.OrdinalIgnoreCase))?.DatabaseName;
    }

    private static IndexUpgradeCollectionState Describe(CollectionPagingIndexes collection,
        LegacyIndexClassification? classification)
    {
        // The category belongs to the collection: all its legacy indexes have the same one.
        LegacyIndexCategory? category = null;
        string? modelId = null;
        if (classification != null && collection.Legacy.Count > 0)
        {
            var notAvailable =
                classification.NotAvailable.FirstOrDefault(i => i.Index.CollectionName == collection.CollectionName);
            modelId = notAvailable?.ModelId;
            category = notAvailable != null
                ? LegacyIndexCategory.ModelNotAvailable
                : classification.Orphaned.Any(i => i.CollectionName == collection.CollectionName)
                    ? LegacyIndexCategory.Orphaned
                    : LegacyIndexCategory.Managed;
        }

        return new IndexUpgradeCollectionState(collection.CollectionName, collection.Legacy.Count,
            collection.UpgradedCount, category, modelId);
    }

    private async Task<LegacyIndexClassification?> TryClassifyAsync(string databaseName,
        IReadOnlyList<LegacyIndex> legacy, CancellationToken cancellationToken)
    {
        try
        {
            return await LegacyIndexClassification.ClassifyAsync(collectionRoots, databaseName, legacy, cancellationToken);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(e, "Could not read the collection roots of database '{DatabaseName}'", databaseName);
            return null;
        }
    }
}
