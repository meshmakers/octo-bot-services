using System.Text.Json;
using Hangfire;
using Meshmakers.Octo.Backend.BotServices.Services;
using Meshmakers.Octo.Backend.Jobs;
using Meshmakers.Octo.Backend.Jobs.Jobs;
using Meshmakers.Octo.Backend.Jobs.Jobs.Operations;
using Meshmakers.Octo.Backend.Jobs.Services;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.ConstructionKit.Models.System.Bot.Generated.System.Bot.v3;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands;
using Meshmakers.Octo.Services.Methods;
using Meshmakers.Octo.Services.Methods.Authorization;
using Meshmakers.Octo.Services.Methods.Operations;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Backend.BotServices.Methods;

/// <summary>Declared errors and shared steps of the CK and RT import methods of <c>TenantRepository</c> (AB#10950).</summary>
public static class TenantRepositoryImportErrors
{
    /// <summary>Declared error: the CK import job failed.</summary>
    public const string CkImportFailed = "CK_IMPORT_FAILED";

    /// <summary>Declared error: the CK import job was interrupted and is not started again.</summary>
    public const string CkImportInterrupted = "CK_IMPORT_INTERRUPTED";

    /// <summary>Declared error: the RT import job failed.</summary>
    public const string RtImportFailed = "RT_IMPORT_FAILED";

    /// <summary>Declared error: the RT import job was interrupted and is not started again.</summary>
    public const string RtImportInterrupted = "RT_IMPORT_INTERRUPTED";

    /// <summary>Declared error of ImportRt-1: the caller has no subject (client-credentials token).</summary>
    public const string CallerIdentityRequired = "CALLER_IDENTITY_REQUIRED";

    /// <summary>Error parameter with the message of a refusal.</summary>
    public const string MessageParameter = "message";

    /// <summary>Error parameter with the details of a refusal (blockers, compile errors, refused models).</summary>
    public const string DetailsParameter = "details";

    /// <summary>
    ///     Error parameter of <c>CK_UPGRADE_BLOCKED</c> (AB#10950): the judged update set as a JSON array of full model
    ///     ids, as the <c>updateSet</c> of the REST refusal.
    /// </summary>
    public const string UpdateSetParameter = "updateSet";

    /// <summary>
    ///     Error parameter of <c>CK_UPGRADE_BLOCKED</c> (AB#10950): every blocker as a JSON array of objects with the
    ///     members of the REST refusal's <c>blockers</c> (dependent, update, kind, subject, code, message,
    ///     dependentIsInUpdateSet, suggestedDependentUpdate, resolveHint), so a caller prints the same list.
    /// </summary>
    public const string BlockersParameter = "blockers";

    /// <summary>
    ///     Error parameter of <c>CK_MODEL_COMPILE_FAILED</c> (AB#10950): every compile error as a JSON array of objects
    ///     with the members of the REST refusal's <c>errors</c> (messageNumber, level, file, elementPath, message,
    ///     parameters), so a caller prints the same findings.
    /// </summary>
    public const string ErrorsParameter = "errors";

    /// <summary>Error parameter of <c>CK_MODEL_COMPILE_FAILED</c> (AB#10950): every compile warning, as <see cref="ErrorsParameter" />.</summary>
    public const string WarningsParameter = "warnings";

    /// <summary>Error parameter of <c>CK_MODEL_COMPILE_FAILED</c> (AB#10950): the refused file name, as the REST <c>fileName</c>.</summary>
    public const string FileNameParameter = "fileName";

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    /// <summary><see cref="BotJobMethodErrors.ReasonParameter" /> of a failed import: the pre-check did not answer.</summary>
    public const string PreCheckUnavailableReason = "pre-check-unavailable";

    /// <summary>How long the work waits for the asset repository's pre-check (a draft compile can take a while).</summary>
    public static readonly TimeSpan PreCheckTimeout = TimeSpan.FromMinutes(5);

    /// <summary>The content type of an uploaded model or data file by its extension, as the import job reads it.</summary>
    public static string ContentTypeOf(string? fileName, string? announcedContentType)
    {
        var extension = Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant();
        switch (extension)
        {
            case ".zip":
                return MimeTypes.MimeTypeZip;
            case ".json":
                return MimeTypes.MimeTypeJson;
            case ".yaml":
            case ".yml":
                return MimeTypes.MimeTypeYaml;
        }

        var announced = announcedContentType?.Trim().ToLowerInvariant();
        return announced is MimeTypes.MimeTypeZip or MimeTypes.MimeTypeXZipCompressed or MimeTypes.MimeTypeJson
            or MimeTypes.MimeTypeYaml
            ? announced
            : MimeTypes.Unknown;
    }

    /// <summary>
    ///     The outcome of a refused pre-check: its code when the method declares it, otherwise <c>CK_IMPORT_INVALID</c>
    ///     with the original message (a method never answers an undeclared code).
    /// </summary>
    internal static CkMethodOutcome<TResult> Refusal<TResult>(CkImportPreCheckResponse response,
        IReadOnlySet<string> declaredCodes) where TResult : class
    {
        var code = response.ErrorCode is { } c && declaredCodes.Contains(c) ? c : CkImportPreCheckResponse.InvalidCode;
        var parameters = new List<(string Name, string Value)>
            { (MessageParameter, response.Message ?? "The import was refused.") };
        if (response.Details.Count > 0)
        {
            parameters.Add((DetailsParameter, string.Join("; ", response.Details)));
        }

        if (code == CkImportPreCheckResponse.UpgradeBlockedCode && response.Blockers.Count > 0)
        {
            parameters.Add((UpdateSetParameter, JsonSerializer.Serialize(response.UpdateSet, WebJson)));
            parameters.Add((BlockersParameter, JsonSerializer.Serialize(response.Blockers, WebJson)));
        }

        if (code == CkImportPreCheckResponse.CompileFailedCode && response.CompileErrors.Count > 0)
        {
            parameters.Add((ErrorsParameter, JsonSerializer.Serialize(response.CompileErrors, WebJson)));
            parameters.Add((WarningsParameter, JsonSerializer.Serialize(response.CompileWarnings, WebJson)));
            if (!string.IsNullOrEmpty(response.FileName))
            {
                parameters.Add((FileNameParameter, response.FileName));
            }
        }

        return CkMethodOutcome<TResult>.Fail(code, [.. parameters]);
    }

    /// <summary>Who asked, for the WARN line of a forced breaking update; never a token.</summary>
    internal static string? DescribeCaller(CkMethodPrincipal? principal) =>
        principal?.SubjectId is { } subject ? $"subject '{subject}'"
        : principal?.ClientId is { } client ? $"client '{client}'"
        : null;
}

/// <summary>
///     Enqueues the CK import job with the keys the asset repository judged and follows it (ImportCk-1,
///     ImportFromCatalog-1).
/// </summary>
internal sealed class CkImportJobRunner(
    IBackgroundJobClient backgroundJobClient,
    IJobStorageAccessor jobStorage,
    ICommandClient<CkImportPreCheckRequest> preCheckClient,
    IOptions<BotJobMethodOptions> options,
    TimeProvider timeProvider,
    ILogger logger)
{
    /// <summary>Asks the asset repository; <c>null</c> when it did not answer (logged).</summary>
    public async Task<CkImportPreCheckResponse?> PreCheckAsync(CkImportPreCheckRequest request, CancellationToken ct)
    {
        try
        {
            return await preCheckClient.GetResponse<CkImportPreCheckResponse>(request, ct,
                TenantRepositoryImportErrors.PreCheckTimeout);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "The CK import pre-check of tenant '{TenantId}' did not answer", request.TenantId);
            return null;
        }
    }

    /// <summary>The import of an unanswered pre-check: failed, nothing queued.</summary>
    public static CkMethodOutcome<TResult> PreCheckUnavailable<TResult>() where TResult : class =>
        CkMethodOutcome<TResult>.Fail(TenantRepositoryImportErrors.CkImportFailed,
            (BotJobMethodErrors.ReasonParameter, TenantRepositoryImportErrors.PreCheckUnavailableReason));

    /// <summary>Enqueues the job with exactly the judged keys, follows it and builds the result.</summary>
    public async Task<CkMethodOutcome<TResult>> RunAsync<TResult>(string tenantId, CkImportPreCheckResponse accepted,
        string? subjectId, string? clientId, Func<RtCkImportResultRecord, TResult> wrap,
        ICkMethodOperationProgress progress, CancellationToken ct) where TResult : class
    {
        ct.ThrowIfCancellationRequested();
        var operationId = progress.OperationId;
        var keys = accepted.CacheKeys.ToList();
        var jobId = backgroundJobClient.Enqueue<IImportModelJob>(job =>
            job.ImportCkForOperationAsync(tenantId, keys, operationId, null, BotCancellationToken.Null));

        var relay = new JobOperationRelay(jobStorage, timeProvider, logger);
        relay.RecordStart(jobId, tenantId, operationId, OperationJobParameterNames.Generic, subjectId, clientId);
        logger.LogInformation(
            "CK import of {Count} model(s) to tenant '{TenantId}' enqueued as job '{JobId}' for method operation '{OperationId}'",
            keys.Count, tenantId, jobId, operationId);

        var end = await relay.FollowAsync(jobId, tenantId, OperationJobParameterNames.Generic, DumpStages.Queued,
            options.Value.PollInterval, progress, ct);
        if (end.Kind == JobOperationEndKind.Succeeded)
        {
            return CkMethodOutcome<TResult>.Ok(wrap(new RtCkImportResultRecord
            {
                JobId = jobId,
                ModelIds = RtRecordLists.Of(accepted.ModelIds)
            }));
        }

        var code = end.Kind == JobOperationEndKind.Interrupted
            ? TenantRepositoryImportErrors.CkImportInterrupted
            : TenantRepositoryImportErrors.CkImportFailed;
        logger.LogWarning("CK import job '{JobId}' of tenant '{TenantId}' did not succeed ({Code})", jobId, tenantId,
            code);
        return CkMethodOutcome<TResult>.Fail(code, BotJobMethodErrors.FailureParameters(end, jobId));
    }
}

/// <summary>
///     Handler of the asynchronous method <c>System.Bot/TenantRepository.ImportCk-1</c> (AB#10950, Feature AB#5706 F6.1):
///     imports an uploaded CK model file with the checks of the REST endpoint <c>{tenantId}/v1/Models/ImportCk</c>.
/// </summary>
/// <remarks>
///     <see cref="HandleAsync" /> checks the upload and accepts. The work copies the upload into the tenant's
///     distributed cache under a staging key, asks the asset repository to judge it (<see cref="CkImportPreCheckRequest" />:
///     draft compile, service-managed refusal, tenant upgrade guard), deletes the staging key and the upload whatever the
///     answer, and only on acceptance enqueues <c>IImportModelJob.ImportCkForOperationAsync</c> with the keys the asset
///     repository wrote, never the staging key. A refusal ends the operation with its declared error, nothing is queued.
/// </remarks>
public sealed class TenantRepositoryImportCkHandler(
    IBackgroundJobClient backgroundJobClient,
    IJobStorageAccessor jobStorage,
    ISharedUploadStore sharedUploads,
    IBackupFileStorageService backupFileStorage,
    MethodUploadCopy uploadCopy,
    IDistributedCacheService distributedCache,
    ICommandClient<CkImportPreCheckRequest> preCheckClient,
    IOptions<BotJobMethodOptions> options,
    TimeProvider timeProvider,
    ILogger<TenantRepositoryImportCkHandler> logger)
    : ICkMethodHandler<TenantRepositoryImportCkParameters, TenantRepositoryImportCkResult>
{
    private static readonly IReadOnlySet<string> DeclaredRefusals = new HashSet<string>
    {
        CkImportPreCheckResponse.CompileFailedCode, CkImportPreCheckResponse.ServiceManagedCode,
        CkImportPreCheckResponse.UpgradeBlockedCode, CkImportPreCheckResponse.InvalidCode
    };

    /// <inheritdoc />
    public async Task<CkMethodOutcome<TenantRepositoryImportCkResult>> HandleAsync(
        CkMethodContext<TenantRepositoryImportCkParameters> context, CancellationToken cancellationToken)
    {
        var parameters = context.Parameters;
        if (string.IsNullOrWhiteSpace(parameters.TusFileId))
        {
            return CkMethodOutcome<TenantRepositoryImportCkResult>.ValidationFailed("tusFileId", "required");
        }

        var tenantId = context.TenantId;
        var tusFileId = parameters.TusFileId;
        var fileName = string.IsNullOrWhiteSpace(parameters.FileName) ? null : parameters.FileName;
        var force = parameters.ForceBreakingUpdate ?? false;
        var subjectId = context.CallerPrincipal?.SubjectId;
        var clientId = context.CallerPrincipal?.ClientId;
        var callerDescription = TenantRepositoryImportErrors.DescribeCaller(context.CallerPrincipal);

        var problem = await StagedUploadCheck.CheckAsync(sharedUploads, backupFileStorage, tenantId, tusFileId,
            StagedUploadPurpose.ModelImport, cancellationToken, UploadPurposeMetadata.CkImportMaxBytes);
        if (problem != StagedUploadProblem.None)
        {
            return CkMethodOutcome<TenantRepositoryImportCkResult>.Fail(BotJobMethodErrors.UploadNotFound,
                BotJobMethodErrors.UploadReason(problem));
        }

        return CkMethodOutcome<TenantRepositoryImportCkResult>.Accepted((progress, ct) =>
            RunAsync(tenantId, tusFileId, fileName, force, subjectId, clientId, callerDescription, progress, ct));
    }

    internal async Task<CkMethodOutcome<TenantRepositoryImportCkResult>> RunAsync(string tenantId, string tusFileId,
        string? fileName, bool forceBreakingUpdate, string? subjectId, string? clientId, string? callerDescription,
        ICkMethodOperationProgress progress, CancellationToken ct)
    {
        var runner = new CkImportJobRunner(backgroundJobClient, jobStorage, preCheckClient, options, timeProvider,
            logger);
        var metadata = await uploadCopy.ReadMetadataAsync(tenantId, tusFileId, ct);
        var name = fileName ?? metadata.FileName ?? "model";
        var contentType = TenantRepositoryImportErrors.ContentTypeOf(name, metadata.ContentType);

        CkImportPreCheckResponse? answer;
        string? stagingKey = null;
        try
        {
            stagingKey = await uploadCopy.CopyToCacheAsync(tenantId, tusFileId, contentType, name, ct);
            if (stagingKey == null)
            {
                return CkMethodOutcome<TenantRepositoryImportCkResult>.Fail(BotJobMethodErrors.UploadNotFound,
                    (BotJobMethodErrors.ReasonParameter, BotJobMethodErrors.UploadMissingReason));
            }

            answer = await runner.PreCheckAsync(new CkImportPreCheckRequest(tenantId, CkImportPreCheckKind.File)
            {
                StagedCacheKey = stagingKey,
                FileName = name,
                ContentType = contentType,
                ForceBreakingUpdate = forceBreakingUpdate,
                CallerDescription = callerDescription
            }, ct);
        }
        finally
        {
            // The job never reads the staging key or the upload: only the keys the asset repository wrote (abuse case 7).
            if (stagingKey != null)
            {
                await DeleteQuietlyAsync(tenantId, stagingKey);
            }

            await uploadCopy.DeleteUploadAsync(tenantId, tusFileId);
        }

        if (answer == null)
        {
            return CkImportJobRunner.PreCheckUnavailable<TenantRepositoryImportCkResult>();
        }

        if (!answer.Accepted)
        {
            logger.LogInformation("CK import to tenant '{TenantId}' refused by the pre-check ({Code})", tenantId,
                answer.ErrorCode);
            return TenantRepositoryImportErrors.Refusal<TenantRepositoryImportCkResult>(answer, DeclaredRefusals);
        }

        return await runner.RunAsync(tenantId, answer, subjectId, clientId,
            r => new TenantRepositoryImportCkResult { Value = r }, progress, ct);
    }

    private async Task DeleteQuietlyAsync(string tenantId, string key)
    {
        try
        {
            await distributedCache.DeleteCacheStreamAsync(tenantId, key);
        }
        catch (Exception e)
        {
            // It expires with the cache (one hour).
            logger.LogWarning(e, "Staging cache stream '{Key}' of tenant '{TenantId}' not deleted", key, tenantId);
        }
    }
}

/// <summary>
///     Handler of the asynchronous method <c>System.Bot/TenantRepository.ImportFromCatalog-1</c> (AB#10950): imports
///     catalog models in the given order as one job, with the checks of the REST endpoints
///     <c>{tenantId}/v1/Models/ImportFromCatalog</c> and <c>ImportFromCatalogBatch</c>, judged by the asset repository
///     (<see cref="CkImportPreCheckRequest" />) before anything is queued.
/// </summary>
public sealed class TenantRepositoryImportFromCatalogHandler(
    IBackgroundJobClient backgroundJobClient,
    IJobStorageAccessor jobStorage,
    ICommandClient<CkImportPreCheckRequest> preCheckClient,
    IOptions<BotJobMethodOptions> options,
    TimeProvider timeProvider,
    ILogger<TenantRepositoryImportFromCatalogHandler> logger)
    : ICkMethodHandler<TenantRepositoryImportFromCatalogParameters, TenantRepositoryImportFromCatalogResult>
{
    private static readonly IReadOnlySet<string> DeclaredRefusals = new HashSet<string>
    {
        CkImportPreCheckResponse.ServiceManagedCode, CkImportPreCheckResponse.SystemIncompatibleCode,
        CkImportPreCheckResponse.UpgradeBlockedCode, CkImportPreCheckResponse.CatalogModelNotFoundCode,
        CkImportPreCheckResponse.InvalidCode
    };

    /// <inheritdoc />
    public Task<CkMethodOutcome<TenantRepositoryImportFromCatalogResult>> HandleAsync(
        CkMethodContext<TenantRepositoryImportFromCatalogParameters> context, CancellationToken cancellationToken)
    {
        var parameters = context.Parameters;
        if (string.IsNullOrWhiteSpace(parameters.CatalogName))
        {
            return Task.FromResult(
                CkMethodOutcome<TenantRepositoryImportFromCatalogResult>.ValidationFailed("catalogName", "required"));
        }

        var modelIds = (parameters.ModelIds ?? []).Where(m => !string.IsNullOrWhiteSpace(m)).ToList();
        if (modelIds.Count == 0)
        {
            return Task.FromResult(
                CkMethodOutcome<TenantRepositoryImportFromCatalogResult>.ValidationFailed("modelIds", "required"));
        }

        var request = new CkImportPreCheckRequest(context.TenantId, CkImportPreCheckKind.Catalog)
        {
            CatalogName = parameters.CatalogName,
            ModelIds = modelIds,
            ForceBreakingUpdate = parameters.ForceBreakingUpdate ?? false,
            CallerDescription = TenantRepositoryImportErrors.DescribeCaller(context.CallerPrincipal)
        };
        var subjectId = context.CallerPrincipal?.SubjectId;
        var clientId = context.CallerPrincipal?.ClientId;
        return Task.FromResult(CkMethodOutcome<TenantRepositoryImportFromCatalogResult>.Accepted((progress, ct) =>
            RunAsync(request, subjectId, clientId, progress, ct)));
    }

    internal async Task<CkMethodOutcome<TenantRepositoryImportFromCatalogResult>> RunAsync(
        CkImportPreCheckRequest request, string? subjectId, string? clientId, ICkMethodOperationProgress progress,
        CancellationToken ct)
    {
        var runner = new CkImportJobRunner(backgroundJobClient, jobStorage, preCheckClient, options, timeProvider,
            logger);
        var answer = await runner.PreCheckAsync(request, ct);
        if (answer == null)
        {
            return CkImportJobRunner.PreCheckUnavailable<TenantRepositoryImportFromCatalogResult>();
        }

        if (!answer.Accepted)
        {
            logger.LogInformation("Catalog import to tenant '{TenantId}' refused by the pre-check ({Code})",
                request.TenantId, answer.ErrorCode);
            return TenantRepositoryImportErrors.Refusal<TenantRepositoryImportFromCatalogResult>(answer,
                DeclaredRefusals);
        }

        return await runner.RunAsync(request.TenantId, answer, subjectId, clientId,
            r => new TenantRepositoryImportFromCatalogResult { Value = r }, progress, ct);
    }
}

/// <summary>
///     Handler of the asynchronous method <c>System.Bot/TenantRepository.ImportRt-1</c> (AB#10950): imports uploaded
///     runtime data on behalf of the caller, with the identity, roles, client and principal kind the REST endpoint
///     <c>{tenantId}/v1/Models/ImportRt</c> passes. The role is always enforced (method authorization, whatever the REST
///     writer-rule mode); a caller without a subject is refused with <c>CALLER_IDENTITY_REQUIRED</c>.
/// </summary>
public sealed class TenantRepositoryImportRtHandler(
    IBackgroundJobClient backgroundJobClient,
    IJobStorageAccessor jobStorage,
    ISharedUploadStore sharedUploads,
    IBackupFileStorageService backupFileStorage,
    MethodUploadCopy uploadCopy,
    IOptions<BotJobMethodOptions> options,
    TimeProvider timeProvider,
    ILogger<TenantRepositoryImportRtHandler> logger)
    : ICkMethodHandler<TenantRepositoryImportRtParameters, TenantRepositoryImportRtResult>
{
    /// <inheritdoc />
    public async Task<CkMethodOutcome<TenantRepositoryImportRtResult>> HandleAsync(
        CkMethodContext<TenantRepositoryImportRtParameters> context, CancellationToken cancellationToken)
    {
        var parameters = context.Parameters;
        if (string.IsNullOrWhiteSpace(parameters.TusFileId))
        {
            return CkMethodOutcome<TenantRepositoryImportRtResult>.ValidationFailed("tusFileId", "required");
        }

        var principal = context.CallerPrincipal;
        if (principal == null || string.IsNullOrWhiteSpace(principal.SubjectId))
        {
            return CkMethodOutcome<TenantRepositoryImportRtResult>.Fail(
                TenantRepositoryImportErrors.CallerIdentityRequired);
        }

        var tenantId = context.TenantId;
        var tusFileId = parameters.TusFileId;
        var strategy = parameters.ImportStrategy == RtRtImportStrategyEnum.Upsert
            ? ImportStrategy.Upsert
            : ImportStrategy.Insert;
        var caller = RtImportCaller.From(principal);

        var problem = await StagedUploadCheck.CheckAsync(sharedUploads, backupFileStorage, tenantId, tusFileId,
            StagedUploadPurpose.ModelImport, cancellationToken, UploadPurposeMetadata.RtImportMaxBytes);
        if (problem != StagedUploadProblem.None)
        {
            return CkMethodOutcome<TenantRepositoryImportRtResult>.Fail(BotJobMethodErrors.UploadNotFound,
                BotJobMethodErrors.UploadReason(problem));
        }

        return CkMethodOutcome<TenantRepositoryImportRtResult>.Accepted((progress, ct) =>
            RunAsync(tenantId, tusFileId, strategy, caller, progress, ct));
    }

    internal async Task<CkMethodOutcome<TenantRepositoryImportRtResult>> RunAsync(string tenantId, string tusFileId,
        ImportStrategy strategy, RtImportCaller caller, ICkMethodOperationProgress progress, CancellationToken ct)
    {
        string? key;
        try
        {
            var metadata = await uploadCopy.ReadMetadataAsync(tenantId, tusFileId, ct);
            var name = metadata.FileName ?? "data";
            key = await uploadCopy.CopyToCacheAsync(tenantId, tusFileId,
                TenantRepositoryImportErrors.ContentTypeOf(name, metadata.ContentType), name, ct);
        }
        finally
        {
            await uploadCopy.DeleteUploadAsync(tenantId, tusFileId);
        }

        if (key == null)
        {
            return CkMethodOutcome<TenantRepositoryImportRtResult>.Fail(BotJobMethodErrors.UploadNotFound,
                (BotJobMethodErrors.ReasonParameter, BotJobMethodErrors.UploadMissingReason));
        }

        ct.ThrowIfCancellationRequested();
        var operationId = progress.OperationId;
        var jobId = backgroundJobClient.Enqueue<IImportModelJob>(job =>
            job.ImportRtForOperationAsync(tenantId, strategy, key, caller.SubjectId, caller.PrincipalKind,
                caller.RoleNames, caller.ClientId, operationId, null, BotCancellationToken.Null));

        var relay = new JobOperationRelay(jobStorage, timeProvider, logger);
        relay.RecordStart(jobId, tenantId, operationId, OperationJobParameterNames.Generic, caller.SubjectId,
            caller.ClientId);
        logger.LogInformation(
            "RT import to tenant '{TenantId}' enqueued as job '{JobId}' for method operation '{OperationId}'",
            tenantId, jobId, operationId);

        var end = await relay.FollowAsync(jobId, tenantId, OperationJobParameterNames.Generic, DumpStages.Queued,
            options.Value.PollInterval, progress, ct);
        if (end.Kind == JobOperationEndKind.Succeeded)
        {
            return CkMethodOutcome<TenantRepositoryImportRtResult>.Ok(new TenantRepositoryImportRtResult
            {
                Value = new RtRtImportResultRecord { JobId = jobId }
            });
        }

        var code = end.Kind == JobOperationEndKind.Interrupted
            ? TenantRepositoryImportErrors.RtImportInterrupted
            : TenantRepositoryImportErrors.RtImportFailed;
        logger.LogWarning("RT import job '{JobId}' of tenant '{TenantId}' did not succeed ({Code})", jobId, tenantId,
            code);
        return CkMethodOutcome<TenantRepositoryImportRtResult>.Fail(code,
            BotJobMethodErrors.FailureParameters(end, jobId));
    }
}

/// <summary>The caller of an RT import method, copied from the validated principal (the work never keeps the token).</summary>
/// <param name="SubjectId">The caller's <c>sub</c>.</param>
/// <param name="PrincipalKind">Person or client, as the REST endpoint derives it.</param>
/// <param name="RoleNames">The caller's roles.</param>
/// <param name="ClientId">The token's <c>client_id</c>; names the client in log lines, grants nothing.</param>
public sealed record RtImportCaller(
    string SubjectId,
    RtPrincipalKind PrincipalKind,
    IReadOnlyList<string> RoleNames,
    string? ClientId)
{
    /// <summary>
    ///     The caller of a principal with a subject: AB#8705 as REST, a delegated token stays a client and a person's own
    ///     token is interactive; the client id is the token's <c>client_id</c>.
    /// </summary>
    internal static RtImportCaller From(CkMethodPrincipal principal) =>
        new(principal.SubjectId ?? throw new ArgumentException("The principal has no subject.", nameof(principal)),
            principal.IsDelegated ? RtPrincipalKind.Client : RtPrincipalKind.Interactive,
            principal.Roles.ToList(), principal.TokenClientId ?? principal.ClientId);
}
