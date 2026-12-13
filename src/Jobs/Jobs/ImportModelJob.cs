using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Backend.Jobs.Commands;
using Meshmakers.Octo.Backend.Jobs.IndexUpgrade;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Sdk.ServiceClient;
using Hangfire.Server;
using Meshmakers.Octo.Backend.Jobs.Jobs.Operations;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Backend.Jobs.Jobs;

/// <summary>
///     Hangfire Job that implements the import of CK and RT model files
/// </summary>
public class ImportModelJob : IImportModelJob
{
    private readonly ILogger<ImportModelJob> _logger;
    private readonly ISystemContext _systemContext;
    private readonly IDistributedCacheService _distributedCacheService;
    private readonly ICompressionService _compressionService;
    private readonly IImportCkModelCommand _importCkModelCommand;
    private readonly IImportRtModelCommand _importRtModelCommand;
    private readonly IReadOnlyList<TimeSpan> _cacheLookupRetryDelays;
    private readonly ICkImportIndexUpgradeGate? _indexUpgradeGate;
    private readonly IDumpOperationGate? _operationGate;

    /// <summary>
    ///     Waits between the lookups of a cache stream that is not (yet) there (AB#7256): the import is enqueued right
    ///     after the asset repository wrote the file, so the first lookup can be early. Three lookups in total.
    /// </summary>
    internal static readonly IReadOnlyList<TimeSpan> DefaultCacheLookupRetryDelays =
        [TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(2)];

    /// <summary>
    ///     Constructor
    /// </summary>
    /// <param name="logger">Instance of the logger</param>
    /// <param name="systemContext">System context object</param>
    /// <param name="distributedCacheService">Service for distributed caching</param>
    /// <param name="compressionService">Service for compressing and decompressing files</param>
    /// <param name="importCkModelCommand">Command to import a CK model</param>
    /// <param name="importRtModelCommand">Command to import an RT model</param>
    /// <param name="cacheLookupRetryDelays">Waits between repeated lookups of a missing cache stream (tests only)</param>
    /// <param name="indexUpgradeGate">
    ///     AB#9118: a CK import goes before a running index upgrade of its tenant (the upgrade stops before its next
    ///     collection); null = no coordination
    /// </param>
    /// <param name="operationGate">
    ///     AB#10950: the variants for method operations start only while their operation is open; null = not checked
    /// </param>
    public ImportModelJob(ILogger<ImportModelJob> logger, ISystemContext systemContext,
        IDistributedCacheService distributedCacheService, ICompressionService compressionService,
        IImportCkModelCommand importCkModelCommand,
        IImportRtModelCommand importRtModelCommand,
        IReadOnlyList<TimeSpan>? cacheLookupRetryDelays = null,
        ICkImportIndexUpgradeGate? indexUpgradeGate = null,
        IDumpOperationGate? operationGate = null)
    {
        _logger = logger;
        _systemContext = systemContext;
        _distributedCacheService = distributedCacheService;
        _compressionService = compressionService;
        _importCkModelCommand = importCkModelCommand;
        _importRtModelCommand = importRtModelCommand;
        _cacheLookupRetryDelays = cacheLookupRetryDelays ?? DefaultCacheLookupRetryDelays;
        _indexUpgradeGate = indexUpgradeGate;
        _operationGate = operationGate;
    }

    /// <summary>
    ///     Imports a CK model
    /// </summary>
    /// <param name="tenantId">The corresponding tenant id</param>
    /// <param name="key">The key definition in redis</param>
    /// <param name="cancellationToken">A cancellation token to abort the job</param>
    /// <returns></returns>
    public async Task ImportCkAsync(string tenantId, string key,
        IBotCancellationToken? cancellationToken)
    {
        try
        {
            _logger.LogInformation("Reading input file from cache for CK import to \'{TenantId}\'", tenantId);
            var tempFile = await GetTempFile(tenantId, key);

            _logger.LogInformation("Starting import of file \'{TempFile}\'", tempFile);

            using (await EnterIndexUpgradeGateAsync(tenantId, cancellationToken))
            {
                await _importCkModelCommand.ImportAsync(tenantId, tempFile.Item1,
                    cancellationToken?.ShutdownToken);
            }

            await ClearCache(tenantId, key);

            _logger.LogInformation("Import of file \'{TempFile}\' completed", tempFile);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Import failed with error");
            throw;
        }
    }

    /// <inheritdoc />
    public async Task ImportCkBatchAsync(string tenantId, List<string> keys,
        IBotCancellationToken? cancellationToken)
    {
        await ImportCkStepsAsync(tenantId, keys, cancellationToken);

        // AB#7256: the cache streams are cleared only when every step succeeded, so that a retry of the job (see
        // IImportModelJob) finds all of them again. After a failure they expire with the cache (one hour).
        foreach (var key in keys)
        {
            await ClearCache(tenantId, key);
        }

        _logger.LogInformation(
            "Sequential batch import of {Count} CK models to '{TenantId}' completed",
            keys.Count, tenantId);
    }

    /// <inheritdoc />
    public async Task ImportCkForOperationAsync(string tenantId, List<string> keys, string operationId,
        PerformContext? performContext, IBotCancellationToken? cancellationToken)
    {
        var ct = cancellationToken?.ShutdownToken ?? CancellationToken.None;
        try
        {
            await OperationJobGuard.EnterAsync(performContext, OperationJobParameterNames.Generic, _operationGate,
                tenantId, operationId, "CK import", _logger, ct);
            await ImportCkStepsAsync(tenantId, keys, cancellationToken);
            _logger.LogInformation(
                "Import of {Count} CK models to '{TenantId}' for method operation '{OperationId}' completed",
                keys.Count, tenantId, operationId);
        }
        finally
        {
            // AB#10950: no retry needs the streams (at most once); a refused or failed job leaves no cache entry.
            await ClearCacheQuietlyAsync(tenantId, keys);
        }
    }

    private async Task ImportCkStepsAsync(string tenantId, List<string> keys,
        IBotCancellationToken? cancellationToken)
    {
        _logger.LogInformation(
            "Starting sequential batch import of {Count} CK models to '{TenantId}'",
            keys.Count, tenantId);

        using var indexUpgradeHold = await EnterIndexUpgradeGateAsync(tenantId, cancellationToken);
        for (var i = 0; i < keys.Count; i++)
        {
            var key = keys[i];
            try
            {
                _logger.LogInformation(
                    "Batch import step {Step}/{Total}: Reading input file from cache for CK import to '{TenantId}'",
                    i + 1, keys.Count, tenantId);

                var tempFile = await GetTempFile(tenantId, key);

                _logger.LogInformation(
                    "Batch import step {Step}/{Total}: Starting import of file '{TempFile}'",
                    i + 1, keys.Count, tempFile);

                await _importCkModelCommand.ImportAsync(tenantId, tempFile.Item1,
                    cancellationToken?.ShutdownToken);

                _logger.LogInformation(
                    "Batch import step {Step}/{Total}: Import of file '{TempFile}' completed",
                    i + 1, keys.Count, tempFile);
            }
            catch (Exception e)
            {
                _logger.LogError(e,
                    "Batch import step {Step}/{Total}: Import failed with error",
                    i + 1, keys.Count);
                throw;
            }
        }

    }

    /// <inheritdoc />
    public Task ImportRtAsync(string tenantId, ImportStrategy importStrategy, string key,
        IBotCancellationToken? cancellationToken)
    {
        // A job enqueued before AB#6392 carries no caller. It is still a user import: protect, never system.
        return ImportRtAsync(tenantId, importStrategy, key, null, cancellationToken);
    }

    /// <inheritdoc />
    public Task ImportRtAsync(string tenantId, ImportStrategy importStrategy, string key,
        string? initiatedBySubjectId, IBotCancellationToken? cancellationToken)
    {
        // A job enqueued before AB#8705 carries no principal kind: Unknown, refused only by restricted types.
        return ImportRtAsync(tenantId, importStrategy, key, initiatedBySubjectId, RtPrincipalKind.Unknown,
            cancellationToken);
    }

    /// <inheritdoc />
    public Task ImportRtAsync(string tenantId, ImportStrategy importStrategy, string key,
        string? initiatedBySubjectId, RtPrincipalKind initiatedByPrincipalKind, IBotCancellationToken? cancellationToken)
    {
        // A job enqueued before AB#10108 carries no roles: the engine judges it as a caller without roles (fail closed).
        return ImportRtAsync(tenantId, importStrategy, key, initiatedBySubjectId, initiatedByPrincipalKind, null,
            cancellationToken);
    }

    /// <inheritdoc />
    public Task ImportRtAsync(string tenantId, ImportStrategy importStrategy, string key,
        string? initiatedBySubjectId, RtPrincipalKind initiatedByPrincipalKind,
        IReadOnlyList<string>? initiatedByRoleNames, IBotCancellationToken? cancellationToken)
    {
        // A job enqueued before the client id was passed carries no client id: the import's log lines name the client 'none'.
        return ImportRtAsync(tenantId, importStrategy, key, initiatedBySubjectId, initiatedByPrincipalKind,
            initiatedByRoleNames, null, cancellationToken);
    }

    /// <inheritdoc />
    public async Task ImportRtAsync(string tenantId, ImportStrategy importStrategy, string key,
        string? initiatedBySubjectId, RtPrincipalKind initiatedByPrincipalKind,
        IReadOnlyList<string>? initiatedByRoleNames, string? initiatedByClientId,
        IBotCancellationToken? cancellationToken)
    {
        await ImportRtCoreAsync(tenantId, importStrategy, key, initiatedBySubjectId, initiatedByPrincipalKind,
            initiatedByRoleNames, initiatedByClientId, cancellationToken);
        await ClearCache(tenantId, key);
    }

    /// <inheritdoc />
    public async Task ImportRtForOperationAsync(string tenantId, ImportStrategy importStrategy, string key,
        string initiatedBySubjectId, RtPrincipalKind initiatedByPrincipalKind,
        IReadOnlyList<string> initiatedByRoleNames, string? initiatedByClientId, string operationId,
        PerformContext? performContext, IBotCancellationToken? cancellationToken)
    {
        var ct = cancellationToken?.ShutdownToken ?? CancellationToken.None;
        try
        {
            await OperationJobGuard.EnterAsync(performContext, OperationJobParameterNames.Generic, _operationGate,
                tenantId, operationId, "runtime data import", _logger, ct);
            await ImportRtCoreAsync(tenantId, importStrategy, key, initiatedBySubjectId, initiatedByPrincipalKind,
                initiatedByRoleNames, initiatedByClientId, cancellationToken);
        }
        finally
        {
            await ClearCacheQuietlyAsync(tenantId, [key]);
        }
    }

    private async Task ImportRtCoreAsync(string tenantId, ImportStrategy importStrategy, string key,
        string? initiatedBySubjectId, RtPrincipalKind initiatedByPrincipalKind,
        IReadOnlyList<string>? initiatedByRoleNames, string? initiatedByClientId,
        IBotCancellationToken? cancellationToken)
    {
        try
        {
            _logger.LogInformation("Reading input file from cache for RT import to \'{TenantId}\'", tenantId);
            var tempFile = await GetTempFile(tenantId, key);

            _logger.LogInformation("Starting import of file \'{TempFile}\'", tempFile);

            var tenantRepository = await _systemContext.FindTenantRepositoryAsync(tenantId);
            // AB#6392: the session of the import stays the system session; the caller context adds the
            // blueprint-lock protection of opted-in CK types, AB#8705 the principal kind that types with a
            // writeAccess block (AB#8574) check, and AB#10108 the caller's roles, by which the engine applies the
            // caller's data-permission write rules (no roles: judged as a caller without roles, fail closed).
            // The client id names the caller in the engine's log lines (never the subject); grants nothing.
            var caller = (initiatedByRoleNames == null
                    ? RtImportCallerContext.UserInitiated(initiatedBySubjectId, initiatedByPrincipalKind)
                    : RtImportCallerContext.UserInitiated(initiatedBySubjectId, initiatedByPrincipalKind,
                        initiatedByRoleNames))
                .WithClientId(initiatedByClientId);
            await _importRtModelCommand.ImportAsCallerAsync(tenantRepository, tempFile.Item1, tempFile.Item2,
                importStrategy, caller, cancellationToken?.ShutdownToken);

            var lockSummary = _importRtModelCommand.BlueprintLockSummary;
            if (lockSummary.HasFindings)
            {
                _logger.LogWarning(
                    "Import to \'{TenantId}\' by client \'{ClientId}\': {StrippedAttributes} blueprint attribute value(s) of {StrippedEntities} entity(ies) were removed, {Audited} locked entity(ies) were overwritten under an audit-only policy",
                    tenantId, RtLoggableCaller.Name(caller.ClientId), lockSummary.StrippedAttributeCount,
                    lockSummary.StrippedEntityCount, lockSummary.AuditedViolationCount);
            }

            _logger.LogInformation("Import of file \'{TempFile}\' completed", tempFile);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Import failed with error");
            throw;
        }
    }

    private async Task<IDisposable?> EnterIndexUpgradeGateAsync(string tenantId,
        IBotCancellationToken? cancellationToken)
    {
        return _indexUpgradeGate == null
            ? null
            : await _indexUpgradeGate.EnterAsync(tenantId, cancellationToken?.ShutdownToken ?? CancellationToken.None);
    }

    private async Task<Tuple<string, string>> GetTempFile(string tenantId, string key)
    {
        var cacheStream = await _distributedCacheService.GetCacheStreamByIdAsync(tenantId, key);
        for (var attempt = 0; cacheStream == null && attempt < _cacheLookupRetryDelays.Count; attempt++)
        {
            _logger.LogWarning(
                "Cache stream '{Key}' of tenant '{TenantId}' not found, looking again in {Delay} (lookup {Attempt}/{Total})",
                key, tenantId, _cacheLookupRetryDelays[attempt], attempt + 2, _cacheLookupRetryDelays.Count + 1);
            await Task.Delay(_cacheLookupRetryDelays[attempt]);
            cacheStream = await _distributedCacheService.GetCacheStreamByIdAsync(tenantId, key);
        }

        if (cacheStream == null)
        {
            throw JobFailedException.CacheStreamNotFound(tenantId, key);
        }

        var tempFile = Path.GetTempFileName();

        if (cacheStream.ContentType.ToLower() == MimeTypes.MimeTypeZip ||
            cacheStream.ContentType.ToLower() == MimeTypes.MimeTypeXZipCompressed)
        {
            string contentType = MimeTypes.MimeTypeJson;
            await _compressionService.ExtractFileFromZipAsync(cacheStream.Stream, cacheStream.ContentType, files =>
            {
                var compressedFiles = files as CompressedFile[] ?? files.ToArray();
                var jsonFile = compressedFiles.FirstOrDefault(file => HasExtension(file, ".json"));
                if (jsonFile != null)
                {
                    return jsonFile;
                }

                contentType = MimeTypes.MimeTypeYaml;
                return compressedFiles.FirstOrDefault(file => HasExtension(file, ".yaml", ".yml"))
                       ?? throw JobFailedException.NoModelFileInZip();
            }, tempFile);
            return new Tuple<string, string>(tempFile, contentType);
        }

        if (cacheStream.ContentType.ToLower() == MimeTypes.MimeTypeJson ||
            cacheStream.ContentType.ToLower() == MimeTypes.MimeTypeYaml ||
            cacheStream.ContentType.ToLower() == MimeTypes.Unknown)
        {
            var contentType = cacheStream.ContentType;
            if (cacheStream.ContentType.ToLower() == MimeTypes.Unknown)
            {
                contentType = MimeTypes.MimeTypeYaml;
            }

            await using var streamWriter = new StreamWriter(tempFile);
            await cacheStream.Stream.CopyToAsync(streamWriter.BaseStream);
            return new Tuple<string, string>(tempFile, contentType);
        }

        throw JobFailedException.ContentTypeNotSupported(cacheStream.ContentType);
    }

    private static bool HasExtension(CompressedFile file, params string[] extensions)
    {
        var fileExtension = Path.GetExtension(file.Name);
        return extensions.Any(extension => string.Equals(fileExtension, extension, StringComparison.OrdinalIgnoreCase));
    }

    private async Task ClearCacheQuietlyAsync(string tenantId, IEnumerable<string> keys)
    {
        foreach (var key in keys)
        {
            try
            {
                await ClearCache(tenantId, key);
            }
            catch (Exception e)
            {
                // The stream expires with the cache (one hour).
                _logger.LogWarning(e, "Cache stream '{Key}' of tenant '{TenantId}' not deleted", key, tenantId);
            }
        }
    }

    private async Task ClearCache(string tenantId, string key)
    {
        await _distributedCacheService.DeleteCacheStreamAsync(tenantId, key);
    }
}