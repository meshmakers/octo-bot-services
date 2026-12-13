using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Meshmakers.Octo.Backend.BotServices.Methods;
using Meshmakers.Octo.Backend.Jobs.Jobs;
using Meshmakers.Octo.Backend.Jobs.Services;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.ConstructionKit.Models.System.Bot.Generated.System.Bot.v3;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Methods;
using Meshmakers.Octo.Services.Methods;
using Meshmakers.Octo.Services.Methods.Authorization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meshmakers.Octo.Backend.Jobs.Tests.Methods;

/// <summary>
///     AB#10950: the handlers of <c>System.Bot/TenantRepository.ImportCk-1</c>, <c>ImportFromCatalog-1</c> and
///     <c>ImportRt-1</c>. Abuse cases of the work item (comment 6755439): 2 (RT import without a subject), 5 and 6
///     (refusals of the asset repository's pre-check end the operation with the declared code and queue nothing), 7 (the job
///     imports exactly the keys the pre-check answered, never the staging key or the upload) and 8 (an unusable upload or an
///     upload of another tenant is <c>UPLOAD_NOT_FOUND</c>, nothing queued). The role side of cases 1-3 is
///     <c>SystemBotCkLanguage2Tests.TenantRepository_DeclaresTheImportMethodsWithTheRestRoles</c>.
/// </summary>
public class TenantRepositoryImportHandlerTests
{
    private const string Tenant = "tenant-1";
    private const string JobId = "job-9";
    private const string UploadId = "upload-1";
    private const string StagingKey = "staging-key";

    private readonly IBackgroundJobClient _jobs = Substitute.For<IBackgroundJobClient>();
    private readonly GenericFakeJobStorage _storage = new();
    private readonly RecordingOperationProgress _progress = new();
    private readonly ISharedUploadStore _uploads = Substitute.For<ISharedUploadStore>();
    private readonly IBackupFileStorageService _backupFiles = Substitute.For<IBackupFileStorageService>();
    private readonly IBotArtifactStorage _artifacts = Substitute.For<IBotArtifactStorage>();
    private readonly IDistributedCacheService _cache = Substitute.For<IDistributedCacheService>();
    private readonly ICommandClient<CkImportPreCheckRequest> _preCheck =
        Substitute.For<ICommandClient<CkImportPreCheckRequest>>();
    private readonly List<string> _scratchFiles = [];
    private CkImportPreCheckRequest? _askedPreCheck;
    private Job? _enqueued;

    public TenantRepositoryImportHandlerTests()
    {
        _jobs.Create(Arg.Any<Job>(), Arg.Any<IState>()).Returns(call =>
        {
            _enqueued = call.ArgAt<Job>(0);
            return JobId;
        });
        _backupFiles.GetTusUploadFilePath(Arg.Any<string>(), Arg.Any<string>())
            .Returns(Path.Combine(Path.GetTempPath(), $"no-such-upload-{Guid.NewGuid():N}"));
        _artifacts.CreateScratchFilePath(Arg.Any<string>()).Returns(_ =>
        {
            var path = Path.Combine(Path.GetTempPath(), $"import-test-{Guid.NewGuid():N}");
            _scratchFiles.Add(path);
            return path;
        });
        _cache.CreateStreamAsync(Tenant, Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<TimeSpan?>()).Returns(StagingKey);
    }

    // ---- ImportCk-1: synchronous checks (abuse case 8) ----

    [Test]
    [Arguments(null, false, BotJobMethodErrors.UploadMissingReason)]
    [Arguments(100L, false, BotJobMethodErrors.UploadIncompleteReason)]
    public async Task ImportCk_UnusableUpload_IsUploadNotFoundAndQueuesNothing(long? tusLength, bool complete,
        string reason)
    {
        if (tusLength != null)
        {
            _uploads.GetAsync(Tenant, UploadId, Arg.Any<CancellationToken>())
                .Returns(new SharedUpload(UploadId, tusLength.Value, ""));
            _uploads.IsCompleteAsync(Tenant, UploadId, Arg.Any<CancellationToken>()).Returns(complete);
        }

        var outcome = await CkHandler().HandleAsync(CkContext(), CancellationToken.None);

        await Assert.That(outcome.Failure!.Code).IsEqualTo(BotJobMethodErrors.UploadNotFound);
        await Assert.That(outcome.Failure.Parameters["reason"]).IsEqualTo(reason);
        await Assert.That(_enqueued).IsNull();
        await _preCheck.DidNotReceiveWithAnyArgs().GetResponse<CkImportPreCheckResponse>(default!);
    }

    [Test]
    public async Task ImportCk_UploadOfAnotherTenant_IsUploadNotFound()
    {
        _uploads.FindStagedAsync("other-tenant", UploadId, Arg.Any<CancellationToken>()).Returns(("f", 10L));

        var outcome = await CkHandler().HandleAsync(CkContext(), CancellationToken.None);

        await Assert.That(outcome.Failure!.Code).IsEqualTo(BotJobMethodErrors.UploadNotFound);
        await Assert.That(_enqueued).IsNull();
    }

    [Test]
    public async Task ImportCk_UsableUpload_AcceptsWithoutSideEffects()
    {
        StagedUpload();

        var outcome = await CkHandler().HandleAsync(CkContext(), CancellationToken.None);

        await Assert.That(outcome.IsAccepted).IsTrue();
        await Assert.That(_enqueued).IsNull();
        await _cache.DidNotReceiveWithAnyArgs().CreateStreamAsync(default!, default!, default!, default!);
    }

    // ---- ImportCk-1: work ----

    [Test]
    public async Task ImportCk_Work_QueuesExactlyTheJudgedKeysAndDeletesStagingAndUpload()
    {
        StagedUpload();
        PreCheckAnswers(CkImportPreCheckResponse.Accept(["judged-1"], ["Basic-2.1.0"]));
        _storage.States.Enqueue("Succeeded");

        var outcome = await CkHandler().RunAsync(Tenant, UploadId, "model.zip", true, "user-1", null,
            "subject 'user-1'", _progress, CancellationToken.None);

        // abuse case 7: the job gets the key the asset repository wrote, never the staging key or the upload
        await Assert.That(_askedPreCheck!.StagedCacheKey).IsEqualTo(StagingKey);
        await Assert.That(_askedPreCheck.Kind).IsEqualTo(CkImportPreCheckKind.File);
        await Assert.That(_askedPreCheck.ForceBreakingUpdate).IsTrue();
        await Assert.That(_askedPreCheck.ContentType).IsEqualTo("application/zip");
        await Assert.That(_enqueued!.Method.Name).IsEqualTo(nameof(IImportModelJob.ImportCkForOperationAsync));
        await Assert.That((List<string>)_enqueued.Args[1]!).IsEquivalentTo(new[] { "judged-1" });
        await Assert.That(_enqueued.Args[2]).IsEqualTo(_progress.OperationId);
        await _cache.Received(1).DeleteCacheStreamAsync(Tenant, StagingKey);
        await _cache.DidNotReceive().DeleteCacheStreamAsync(Tenant, "judged-1");
        await _uploads.Received(1).DeleteAsync(Tenant, UploadId, Arg.Any<CancellationToken>());

        var record = outcome.Value!.Value!;
        await Assert.That(record.JobId).IsEqualTo(JobId);
        await Assert.That(record.ModelIds!.ToArray()).IsEquivalentTo(new[] { "Basic-2.1.0" });
    }

    [Test]
    [Arguments(CkImportPreCheckResponse.ServiceManagedCode)] // abuse case 5
    [Arguments(CkImportPreCheckResponse.CompileFailedCode)] // abuse case 6
    [Arguments(CkImportPreCheckResponse.UpgradeBlockedCode)] // abuse case 6
    [Arguments(CkImportPreCheckResponse.InvalidCode)]
    public async Task ImportCk_Work_RefusedPreCheck_EndsWithTheDeclaredCodeAndQueuesNothing(string code)
    {
        StagedUpload();
        PreCheckAnswers(CkImportPreCheckResponse.Refuse(code, "refused", ["System.Identity-2.0.0"]));

        var outcome = await CkHandler().RunAsync(Tenant, UploadId, "model.zip", false, "user-1", null, null,
            _progress, CancellationToken.None);

        await Assert.That(outcome.Failure!.Code).IsEqualTo(code);
        await Assert.That(outcome.Failure.Parameters["message"]).IsEqualTo("refused");
        await Assert.That(outcome.Failure.Parameters["details"]).IsEqualTo("System.Identity-2.0.0");
        await Assert.That(_enqueued).IsNull();
        // no import cache entry is left: the staging key and the upload are gone
        await _cache.Received(1).DeleteCacheStreamAsync(Tenant, StagingKey);
        await _uploads.Received(1).DeleteAsync(Tenant, UploadId, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ImportCk_Work_UndeclaredRefusalCode_IsImportInvalid()
    {
        StagedUpload();
        PreCheckAnswers(CkImportPreCheckResponse.Refuse(CkImportPreCheckResponse.SystemIncompatibleCode, "old"));

        var outcome = await CkHandler().RunAsync(Tenant, UploadId, "model.json", false, "user-1", null, null,
            _progress, CancellationToken.None);

        await Assert.That(outcome.Failure!.Code).IsEqualTo(CkImportPreCheckResponse.InvalidCode);
        await Assert.That(outcome.Failure.Parameters["message"]).IsEqualTo("old");
        await Assert.That(_enqueued).IsNull();
    }

    private static CkImportPreCheckResponse UpgradeBlockedAnswer() =>
        CkImportPreCheckResponse.RefuseUpgradeBlocked("blocked", ["Basic-3.0.0"],
        [
            new CkImportUpgradeBlocker
            {
                Dependent = "Energy-1.0.0", Update = "Basic-3.0.0", Kind = "DependencyPin",
                Subject = "Basic-[2.0,3.0)", Code = "CK_PIN_UNSATISFIED", Message = "Energy-1.0.0 pins Basic-[2.0,3.0).",
                SuggestedDependentUpdate = "Energy-2.0.0", ResolveHint = "Import Energy-2.0.0 in the same set."
            }
        ], ["Energy-1.0.0 [DependencyPin Basic-[2.0,3.0)] by Basic-3.0.0"]);

    // AB#10950: the members of the REST refusal's blockers (CkUpgradeBlockerDto, camelCase), in its order.
    private const string RestBlockersJson =
        "[{\"dependent\":\"Energy-1.0.0\",\"update\":\"Basic-3.0.0\",\"kind\":\"DependencyPin\"," +
        "\"subject\":\"Basic-[2.0,3.0)\",\"code\":\"CK_PIN_UNSATISFIED\"," +
        "\"message\":\"Energy-1.0.0 pins Basic-[2.0,3.0).\",\"dependentIsInUpdateSet\":false," +
        "\"suggestedDependentUpdate\":\"Energy-2.0.0\",\"resolveHint\":\"Import Energy-2.0.0 in the same set.\"}]";

    [Test]
    public async Task ImportCk_Work_UpgradeBlocked_CarriesTheStructuredBlockersOfTheRestRefusal()
    {
        StagedUpload();
        PreCheckAnswers(UpgradeBlockedAnswer());

        var outcome = await CkHandler().RunAsync(Tenant, UploadId, "model.json", false, "user-1", null, null,
            _progress, CancellationToken.None);

        await Assert.That(outcome.Failure!.Code).IsEqualTo(CkImportPreCheckResponse.UpgradeBlockedCode);
        await Assert.That(outcome.Failure.Parameters[TenantRepositoryImportErrors.BlockersParameter])
            .IsEqualTo(RestBlockersJson);
        await Assert.That(outcome.Failure.Parameters[TenantRepositoryImportErrors.UpdateSetParameter])
            .IsEqualTo("""["Basic-3.0.0"]""");
        // the short texts stay for older callers
        await Assert.That(outcome.Failure.Parameters["details"])
            .IsEqualTo("Energy-1.0.0 [DependencyPin Basic-[2.0,3.0)] by Basic-3.0.0");
        await Assert.That(_enqueued).IsNull();
    }

    [Test]
    public async Task ImportFromCatalog_Work_UpgradeBlocked_CarriesTheStructuredBlockersOfTheRestRefusal()
    {
        PreCheckAnswers(UpgradeBlockedAnswer());
        var request = new CkImportPreCheckRequest(Tenant, CkImportPreCheckKind.Catalog)
        {
            CatalogName = "public", ModelIds = ["Basic-3.0.0"]
        };

        var outcome = await CatalogHandler().RunAsync(request, "user-1", null, _progress, CancellationToken.None);

        await Assert.That(outcome.Failure!.Code).IsEqualTo(CkImportPreCheckResponse.UpgradeBlockedCode);
        await Assert.That(outcome.Failure.Parameters[TenantRepositoryImportErrors.BlockersParameter])
            .IsEqualTo(RestBlockersJson);
        await Assert.That(outcome.Failure.Parameters[TenantRepositoryImportErrors.UpdateSetParameter])
            .IsEqualTo("""["Basic-3.0.0"]""");
    }

    // AB#10950: the members of the REST refusal's errors/warnings (CkModelValidationMessageDto, camelCase), in its order.
    private const string RestErrorsJson =
        "[{\"messageNumber\":42,\"level\":\"Error\",\"file\":\"types/pump.yaml\"," +
        "\"elementPath\":\"M/Pump-1.FlowRate\",\"message\":\"Attribute FlowRate is not defined.\"," +
        "\"parameters\":{\"attribute\":\"FlowRate\"}}]";

    private const string RestWarningsJson =
        "[{\"messageNumber\":7,\"level\":\"Warning\",\"file\":null,\"elementPath\":null," +
        "\"message\":\"unused\",\"parameters\":{}}]";

    [Test]
    public async Task ImportCk_Work_CompileFailed_CarriesEveryFindingOfTheRestRefusal()
    {
        StagedUpload();
        PreCheckAnswers(CkImportPreCheckResponse.RefuseCompileFailed("does not compile", "draft.zip",
            [
                new CkImportCompileFinding
                {
                    MessageNumber = 42, Level = "Error", File = "types/pump.yaml", ElementPath = "M/Pump-1.FlowRate",
                    Message = "Attribute FlowRate is not defined.",
                    Parameters = new Dictionary<string, string> { ["attribute"] = "FlowRate" }
                }
            ],
            [new CkImportCompileFinding { MessageNumber = 7, Level = "Warning", Message = "unused" }],
            ["[42] Attribute FlowRate is not defined."]));

        var outcome = await CkHandler().RunAsync(Tenant, UploadId, "draft.zip", false, "user-1", null, null,
            _progress, CancellationToken.None);

        await Assert.That(outcome.Failure!.Code).IsEqualTo(CkImportPreCheckResponse.CompileFailedCode);
        await Assert.That(outcome.Failure.Parameters[TenantRepositoryImportErrors.ErrorsParameter])
            .IsEqualTo(RestErrorsJson);
        await Assert.That(outcome.Failure.Parameters[TenantRepositoryImportErrors.WarningsParameter])
            .IsEqualTo(RestWarningsJson);
        await Assert.That(outcome.Failure.Parameters[TenantRepositoryImportErrors.FileNameParameter])
            .IsEqualTo("draft.zip");
        // the short texts stay for older callers
        await Assert.That(outcome.Failure.Parameters["details"]).IsEqualTo("[42] Attribute FlowRate is not defined.");
        await Assert.That(_enqueued).IsNull();
    }

    [Test]
    public async Task ImportCk_Work_CompileFailedOfAnOlderAssetRepository_HasNoFindingParameters()
    {
        StagedUpload();
        PreCheckAnswers(CkImportPreCheckResponse.Refuse(CkImportPreCheckResponse.CompileFailedCode, "does not compile",
            ["[42] broken"]));

        var outcome = await CkHandler().RunAsync(Tenant, UploadId, "draft.zip", false, "user-1", null, null,
            _progress, CancellationToken.None);

        await Assert.That(outcome.Failure!.Code).IsEqualTo(CkImportPreCheckResponse.CompileFailedCode);
        await Assert.That(outcome.Failure.Parameters.ContainsKey(TenantRepositoryImportErrors.ErrorsParameter))
            .IsFalse();
        await Assert.That(outcome.Failure.Parameters["details"]).IsEqualTo("[42] broken");
    }

    [Test]
    public async Task ImportFromCatalog_Work_UpgradeBlockedOfAnOlderAssetRepository_HasNoBlockerParameters()
    {
        PreCheckAnswers(CkImportPreCheckResponse.Refuse(CkImportPreCheckResponse.UpgradeBlockedCode, "blocked",
            ["Energy-1.0.0 [DependencyPin Basic-[2.0,3.0)] by Basic-3.0.0"]));
        var request = new CkImportPreCheckRequest(Tenant, CkImportPreCheckKind.Catalog)
        {
            CatalogName = "public", ModelIds = ["Basic-3.0.0"]
        };

        var outcome = await CatalogHandler().RunAsync(request, "user-1", null, _progress, CancellationToken.None);

        await Assert.That(outcome.Failure!.Code).IsEqualTo(CkImportPreCheckResponse.UpgradeBlockedCode);
        await Assert.That(outcome.Failure.Parameters.ContainsKey(TenantRepositoryImportErrors.BlockersParameter))
            .IsFalse();
        await Assert.That(outcome.Failure.Parameters.ContainsKey("details")).IsTrue();
    }

    [Test]
    public async Task ImportCk_Work_PreCheckDoesNotAnswer_FailsAndQueuesNothing()
    {
        StagedUpload();
        _preCheck.GetResponse<CkImportPreCheckResponse>(Arg.Any<CkImportPreCheckRequest>(),
            Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>()).ThrowsAsync(new TimeoutException());

        var outcome = await CkHandler().RunAsync(Tenant, UploadId, "model.zip", false, "user-1", null, null,
            _progress, CancellationToken.None);

        await Assert.That(outcome.Failure!.Code).IsEqualTo(TenantRepositoryImportErrors.CkImportFailed);
        await Assert.That(outcome.Failure.Parameters["reason"])
            .IsEqualTo(TenantRepositoryImportErrors.PreCheckUnavailableReason);
        await Assert.That(_enqueued).IsNull();
        await _cache.Received(1).DeleteCacheStreamAsync(Tenant, StagingKey);
    }

    [Test]
    public async Task ImportCk_Work_UploadGoneBeforeTheCopy_IsUploadNotFound()
    {
        // abuse case 8: neither staged nor complete any more
        var outcome = await CkHandler().RunAsync(Tenant, UploadId, "model.zip", false, "user-1", null, null,
            _progress, CancellationToken.None);

        await Assert.That(outcome.Failure!.Code).IsEqualTo(BotJobMethodErrors.UploadNotFound);
        await Assert.That(_enqueued).IsNull();
        await _preCheck.DidNotReceiveWithAnyArgs().GetResponse<CkImportPreCheckResponse>(default!);
    }

    [Test]
    public async Task ImportCk_Work_FailedJob_IsImportFailedWithTheJobId()
    {
        StagedUpload();
        PreCheckAnswers(CkImportPreCheckResponse.Accept(["judged-1"], ["Basic-2.1.0"]));
        _storage.States.Enqueue("Failed");

        var outcome = await CkHandler().RunAsync(Tenant, UploadId, "model.zip", false, "user-1", null, null,
            _progress, CancellationToken.None);

        await Assert.That(outcome.Failure!.Code).IsEqualTo(TenantRepositoryImportErrors.CkImportFailed);
        await Assert.That(outcome.Failure.Parameters["jobId"]).IsEqualTo(JobId);
    }

    [Test]
    public async Task ImportCk_Work_FailedJob_CarriesTheJobExceptionMessageAsTheRestJobStatusDoes()
    {
        // Lane stack AB#10950: a model compiled against an older System failed in the job; the method only said
        // "CK_IMPORT_FAILED (jobId=...)" while the REST job status names the cause.
        StagedUpload();
        PreCheckAnswers(CkImportPreCheckResponse.Accept(["judged-1"], ["Basic-2.4.0"]));
        _storage.FailedExceptionType = "Meshmakers.Octo.ConstructionKit.Contracts.ModelValidationException";
        _storage.FailedExceptionMessage =
            "Model 'Basic-2.4.0' was compiled against 'System-2.5.0' but 'System-2.11.0' is installed.";
        _storage.States.Enqueue("Deleted");

        var outcome = await CkHandler().RunAsync(Tenant, UploadId, "model.zip", false, "user-1", null, null,
            _progress, CancellationToken.None);

        await Assert.That(outcome.Failure!.Code).IsEqualTo(TenantRepositoryImportErrors.CkImportFailed);
        await Assert.That(outcome.Failure.Parameters["jobId"]).IsEqualTo(JobId);
        await Assert.That(outcome.Failure.Parameters[BotJobMethodErrors.MessageParameter])
            .IsEqualTo(_storage.FailedExceptionMessage);
    }

    [Test]
    public async Task ImportCk_Work_FailedJob_CutsAVeryLongExceptionMessage()
    {
        StagedUpload();
        PreCheckAnswers(CkImportPreCheckResponse.Accept(["judged-1"], ["Basic-2.4.0"]));
        _storage.FailedExceptionMessage = new string('x', BotJobMethodErrors.MaxMessageLength + 50);
        _storage.States.Enqueue("Failed");

        var outcome = await CkHandler().RunAsync(Tenant, UploadId, "model.zip", false, "user-1", null, null,
            _progress, CancellationToken.None);

        await Assert.That(outcome.Failure!.Parameters[BotJobMethodErrors.MessageParameter].Length)
            .IsEqualTo(BotJobMethodErrors.MaxMessageLength);
    }

    // ---- ImportFromCatalog-1 ----

    [Test]
    public async Task ImportFromCatalog_MissingModelIds_IsValidationFailed()
    {
        var outcome = await CatalogHandler().HandleAsync(CatalogContext([]), CancellationToken.None);

        await Assert.That(outcome.Failure!.Code).IsEqualTo(CkMethodErrorCodes.MethodValidationFailed);
    }

    [Test]
    [Arguments(CkImportPreCheckResponse.ServiceManagedCode)] // abuse case 5 (catalog id or catalog content)
    [Arguments(CkImportPreCheckResponse.SystemIncompatibleCode)] // abuse case 6
    [Arguments(CkImportPreCheckResponse.CatalogModelNotFoundCode)] // abuse case 6
    [Arguments(CkImportPreCheckResponse.UpgradeBlockedCode)] // abuse case 6
    public async Task ImportFromCatalog_Work_RefusedPreCheck_QueuesNothing(string code)
    {
        PreCheckAnswers(CkImportPreCheckResponse.Refuse(code, "refused"));
        var accepted = await CatalogHandler().HandleAsync(CatalogContext(["System.Identity-2.0.0"]),
            CancellationToken.None);
        await Assert.That(accepted.IsAccepted).IsTrue();
        var request = new CkImportPreCheckRequest(Tenant, CkImportPreCheckKind.Catalog)
        {
            CatalogName = "public", ModelIds = ["System.Identity-2.0.0"], ForceBreakingUpdate = true
        };

        var outcome = await CatalogHandler().RunAsync(request, "user-1", null, _progress, CancellationToken.None);

        await Assert.That(outcome.Failure!.Code).IsEqualTo(code);
        await Assert.That(_enqueued).IsNull();
    }

    [Test]
    public async Task ImportFromCatalog_Work_QueuesTheJudgedKeysInOrder()
    {
        PreCheckAnswers(CkImportPreCheckResponse.Accept(["k-basic", "k-energy"], ["Basic-2.1.0", "Energy-1.0.0"]));
        _storage.States.Enqueue("Succeeded");
        var request = new CkImportPreCheckRequest(Tenant, CkImportPreCheckKind.Catalog)
        {
            CatalogName = "public", ModelIds = ["Basic-2.1.0", "Energy-1.0.0"]
        };

        var outcome = await CatalogHandler().RunAsync(request, "user-1", null, _progress, CancellationToken.None);

        await Assert.That(_askedPreCheck!.CatalogName).IsEqualTo("public");
        await Assert.That((List<string>)_enqueued!.Args[1]!).IsEquivalentTo(new[] { "k-basic", "k-energy" });
        await Assert.That(outcome.Value!.Value!.ModelIds!.ToArray())
            .IsEquivalentTo(new[] { "Basic-2.1.0", "Energy-1.0.0" });
    }

    // ---- ImportRt-1 ----

    [Test]
    public async Task ImportRt_ServiceTokenWithoutSubject_IsCallerIdentityRequired()
    {
        // abuse case 2: a client-credentials token (no sub) with the role is still refused
        StagedUpload();
        var context = RtContext(new CkMethodPrincipal(null, ["TenantManagement"], ["octo_api"])
            { ClientId = "svc" });

        var outcome = await RtHandler().HandleAsync(context, CancellationToken.None);

        await Assert.That(outcome.Failure!.Code).IsEqualTo(TenantRepositoryImportErrors.CallerIdentityRequired);
        await Assert.That(_enqueued).IsNull();
    }

    [Test]
    public async Task ImportRt_UnusableUpload_IsUploadNotFound()
    {
        var outcome = await RtHandler().HandleAsync(RtContext(Person()), CancellationToken.None);

        await Assert.That(outcome.Failure!.Code).IsEqualTo(BotJobMethodErrors.UploadNotFound);
        await Assert.That(_enqueued).IsNull();
    }

    [Test]
    [Arguments(false, RtPrincipalKind.Interactive)]
    [Arguments(true, RtPrincipalKind.Client)]
    public async Task ImportRt_Work_RunsTheJobWithTheCallerOfTheToken(bool delegated, RtPrincipalKind kind)
    {
        StagedUpload();
        _storage.States.Enqueue("Succeeded");
        var principal = Person() with { IsDelegated = delegated, TokenClientId = "studio" };
        var accepted = await RtHandler().HandleAsync(RtContext(principal, RtRtImportStrategyEnum.Upsert),
            CancellationToken.None);
        await Assert.That(accepted.IsAccepted).IsTrue();

        var caller = RtImportCaller.From(principal);
        var outcome = await RtHandler().RunAsync(Tenant, UploadId, ImportStrategy.Upsert, caller, _progress,
            CancellationToken.None);

        await Assert.That(_enqueued!.Method.Name).IsEqualTo(nameof(IImportModelJob.ImportRtForOperationAsync));
        await Assert.That(_enqueued.Args.Take(4).ToArray())
            .IsEquivalentTo(new object?[] { Tenant, ImportStrategy.Upsert, StagingKey, "user-1" });
        await Assert.That(_enqueued.Args[4]).IsEqualTo(kind);
        await Assert.That(_enqueued.Args[6]).IsEqualTo("studio");
        await Assert.That(_enqueued.Args[7]).IsEqualTo(_progress.OperationId);
        await _uploads.Received(1).DeleteAsync(Tenant, UploadId, Arg.Any<CancellationToken>());
        await Assert.That(outcome.Value!.Value!.JobId).IsEqualTo(JobId);
    }

    [Test]
    [Arguments(false, RtPrincipalKind.Interactive)]
    [Arguments(true, RtPrincipalKind.Client)]
    public async Task ImportRt_Caller_IsDerivedFromThePrincipalAsOnRest(bool delegated, RtPrincipalKind kind)
    {
        var principal = Person() with { IsDelegated = delegated, TokenClientId = "cli" };

        var caller = RtImportCaller.From(principal);

        await Assert.That(caller.SubjectId).IsEqualTo("user-1");
        await Assert.That(caller.PrincipalKind).IsEqualTo(kind);
        await Assert.That(caller.RoleNames.ToArray()).IsEquivalentTo(new[] { "DataModelManagement" });
        await Assert.That(caller.ClientId).IsEqualTo("cli");
    }

    // ---- helpers ----

    [Test]
    public async Task ContentType_FollowsTheExtensionThenTheAnnouncedType()
    {
        await Assert.That(TenantRepositoryImportErrors.ContentTypeOf("a.ZIP", null)).IsEqualTo("application/zip");
        await Assert.That(TenantRepositoryImportErrors.ContentTypeOf("a.yml", null)).IsEqualTo("application/x-yaml");
        await Assert.That(TenantRepositoryImportErrors.ContentTypeOf("a", "application/json"))
            .IsEqualTo("application/json");
        await Assert.That(TenantRepositoryImportErrors.ContentTypeOf("a", "text/html"))
            .IsEqualTo("application/octet-stream");
    }

    [Test]
    public async Task TusMetadata_IsParsed()
    {
        var parsed = MethodUploadCopy.ParseMetadata("filename bW9kZWwuemlw,filetype YXBwbGljYXRpb24vemlw,bad !!");

        await Assert.That(parsed["filename"]).IsEqualTo("model.zip");
        await Assert.That(parsed["FILETYPE"]).IsEqualTo("application/zip");
        await Assert.That(parsed.ContainsKey("bad")).IsFalse();
    }

    private void StagedUpload()
    {
        _uploads.FindStagedAsync(Tenant, UploadId, Arg.Any<CancellationToken>()).Returns(("staged.zip", 3L));
        _artifacts.TryWritePlainToFileAsync(Arg.Any<string>(), Tenant, "staged.zip", Arg.Any<string>(),
            Arg.Any<CancellationToken>()).Returns(call =>
        {
            File.WriteAllText(call.ArgAt<string>(3), "abc");
            return true;
        });
    }

    private void PreCheckAnswers(CkImportPreCheckResponse response) =>
        _preCheck.GetResponse<CkImportPreCheckResponse>(Arg.Do<CkImportPreCheckRequest>(r => _askedPreCheck = r),
            Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>()).Returns(response);

    private IOptions<BotJobMethodOptions> FastOptions() =>
        Options.Create(new BotJobMethodOptions { PollInterval = TimeSpan.FromMilliseconds(1) });

    private MethodUploadCopy UploadCopy() =>
        new(_uploads, _artifacts, _backupFiles, _cache, NullLogger<MethodUploadCopy>.Instance);

    private TenantRepositoryImportCkHandler CkHandler() =>
        new(_jobs, _storage, _uploads, _backupFiles, UploadCopy(), _cache, _preCheck, FastOptions(),
            TimeProvider.System, NullLogger<TenantRepositoryImportCkHandler>.Instance);

    private TenantRepositoryImportFromCatalogHandler CatalogHandler() =>
        new(_jobs, _storage, _preCheck, FastOptions(), TimeProvider.System,
            NullLogger<TenantRepositoryImportFromCatalogHandler>.Instance);

    private TenantRepositoryImportRtHandler RtHandler() =>
        new(_jobs, _storage, _uploads, _backupFiles, UploadCopy(), FastOptions(), TimeProvider.System,
            NullLogger<TenantRepositoryImportRtHandler>.Instance);

    private static CkMethodRequest Request(string methodId) =>
        new(Tenant)
        {
            InvocationId = Guid.NewGuid(),
            MethodId = methodId,
            CkTypeId = "System.Bot/TenantRepository",
            DeadlineUtc = DateTime.UtcNow.AddSeconds(15)
        };

    private static CkMethodPrincipal Person() => new("user-1", ["DataModelManagement"], ["octo_api"]);

    private static CkMethodContext<TenantRepositoryImportCkParameters> CkContext() =>
        new(Request(SystemBotCkIds.TenantRepositoryImportCkMethodId),
            new TenantRepositoryImportCkParameters { TusFileId = UploadId, FileName = "model.zip" })
        {
            CallerPrincipal = Person()
        };

    private static CkMethodContext<TenantRepositoryImportFromCatalogParameters> CatalogContext(
        List<string> modelIds) =>
        new(Request(SystemBotCkIds.TenantRepositoryImportFromCatalogMethodId),
            new TenantRepositoryImportFromCatalogParameters { CatalogName = "public", ModelIds = modelIds })
        {
            CallerPrincipal = Person()
        };

    private static CkMethodContext<TenantRepositoryImportRtParameters> RtContext(CkMethodPrincipal principal,
        RtRtImportStrategyEnum? strategy = null) =>
        new(Request(SystemBotCkIds.TenantRepositoryImportRtMethodId),
            new TenantRepositoryImportRtParameters { TusFileId = UploadId, ImportStrategy = strategy })
        {
            CallerPrincipal = principal
        };
}
