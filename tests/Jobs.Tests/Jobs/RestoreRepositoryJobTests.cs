using Meshmakers.Octo.Backend.Jobs.Jobs;
using Meshmakers.Octo.Backend.Jobs.Jobs.Operations;
using Meshmakers.Octo.Backend.Jobs.Secrets;
using Meshmakers.Octo.Backend.Jobs.Services;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Meshmakers.Octo.Backend.Jobs.Tests.Jobs;

public class RestoreRepositoryJobTests
{
    private readonly ILogger<RestoreRepositoryJob> _logger = Substitute.For<ILogger<RestoreRepositoryJob>>();
    private readonly ISystemContext _systemContext = Substitute.For<ISystemContext>();
    private readonly IBackupFileStorageService _backupFileStorage = Substitute.For<IBackupFileStorageService>();

    private RestoreRepositoryJob CreateJob()
    {
        return new RestoreRepositoryJob(_logger, _systemContext, _backupFileStorage);
    }

    [Test]
    public async Task Run_SystemTenantDoesNotExist_ReturnsEarly()
    {
        _systemContext.IsSystemTenantExistingAsync().Returns(false);
        _backupFileStorage.GetTusUploadFilePath(Arg.Any<string>(), Arg.Any<string>()).Returns("/data/tus-uploads/abc123");
        var job = CreateJob();

        await job.Run("tenant-1", "db-1", "abc123", null, false, null, null);

        await _systemContext.DidNotReceive().RestoreTenantAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(),
            Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }

    [Test]
    public async Task Run_SystemTenantDoesNotExist_StillDeletesFile()
    {
        _systemContext.IsSystemTenantExistingAsync().Returns(false);
        _backupFileStorage.GetTusUploadFilePath("tenant-1", "abc123").Returns("/data/tus-uploads/abc123");
        var job = CreateJob();

        await job.Run("tenant-1", "db-1", "abc123", null, false, null, null);

        await _backupFileStorage.Received(1).DeleteFileAsync("/data/tus-uploads/abc123");
    }

    [Test]
    public async Task Run_FileDoesNotExist_ThrowsJobFailedException()
    {
        _systemContext.IsSystemTenantExistingAsync().Returns(true);
        _backupFileStorage.GetTusUploadFilePath("tenant-1", "abc123").Returns("/nonexistent/abc123");
        var job = CreateJob();

        await Assert.That(async () => await job.Run("tenant-1", "db-1", "abc123", null, false, null, null))
            .Throws<JobFailedException>();
    }

    [Test]
    public async Task Run_FileDoesNotExist_DeletesFileInFinally()
    {
        _systemContext.IsSystemTenantExistingAsync().Returns(true);
        _backupFileStorage.GetTusUploadFilePath("tenant-1", "abc123").Returns("/nonexistent/abc123");
        var job = CreateJob();

        try
        {
            await job.Run("tenant-1", "db-1", "abc123", null, false, null, null);
        }
        catch (JobFailedException)
        {
            // Expected
        }

        await _backupFileStorage.Received(1).DeleteFileAsync("/nonexistent/abc123");
    }

    [Test]
    public async Task Run_SuccessfulRestore_DeletesBackupFile()
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(tempFile, "backup content");
            _systemContext.IsSystemTenantExistingAsync().Returns(true);
            _backupFileStorage.GetTusUploadFilePath("tenant-1", "abc123").Returns(tempFile);

            var commandResult = new CommandResult { Success = true };
            _systemContext.RestoreTenantAsync(
                    Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                    Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(),
                    Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>(), Arg.Any<bool>())
                .Returns(commandResult);

            var job = CreateJob();

            await job.Run("tenant-1", "db-1", "abc123", null, false, null, null);

            await _backupFileStorage.Received(1).DeleteFileAsync(tempFile);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Test]
    public async Task Run_TenantNotificationFailed_ReturnsTheClearCacheWarningInTheResult()
    {
        const string deleteWarning = "Tenant 'tenant-1' was dropped, but the tenant-deleted notification failed (bus " +
                                     "down). The services may still hold the tenant's cached state: run ClearCache for " +
                                     "the tenant.";
        const string createWarning = "Tenant 'tenant-1' was restored and attached to database 'db-1', but the " +
                                     "tenant-created notification failed (bus down). The services have not set the " +
                                     "tenant up: run ClearCache for the tenant.";
        var result = await RunWithEngineResultAsync(new CommandResult
        {
            Success = true,
            TenantCreatedNotificationFailed = true,
            Output = createWarning + Environment.NewLine + deleteWarning
        });

        await Assert.That(result!.NotificationWarnings).IsEquivalentTo(new[] { createWarning, deleteWarning });
        await Assert.That(RestoreOperationSummary.From(result).ClearCacheRequired).IsTrue();
    }

    [Test]
    public async Task Run_AllNotificationsPublished_HasNoNotificationWarnings()
    {
        var result = await RunWithEngineResultAsync(new CommandResult { Success = true });

        await Assert.That(result!.NotificationWarnings).IsEmpty();
        await Assert.That(RestoreOperationSummary.From(result).ClearCacheRequired).IsFalse();
    }

    [Test]
    public async Task Run_FailedRestore_KeepsTheClearCacheLineOfTheEngineInTheJobError()
    {
        const string deleteWarning = "Tenant 'tenant-1' was dropped, but the tenant-deleted notification failed (bus " +
                                     "down). The services may still hold the tenant's cached state: run ClearCache for " +
                                     "the tenant.";

        await Assert.That(async () => await RunWithEngineResultAsync(new CommandResult
                { Success = false, ExitCode = 1, Error = "mongorestore failed", Output = deleteWarning }))
            .Throws<JobFailedException>().WithMessageContaining("run ClearCache for the tenant");
    }

    [Test]
    public async Task Run_SystemModelRefusal_FailsTheJobWithTheEngineMessageAsItIs()
    {
        const string refusal = "RESTORE_SYSTEM_MODEL_REFUSED: the restore of tenant 'tenant-1' was refused before the " +
                               "attach. 'System.Identity-3.8.0' (content_differs): its content differs from the " +
                               "published model of the same id. The tenant was not attached.";

        var exception = await Assert.That(async () => await RunWithEngineResultAsync(CommandResult.Failure(refusal)))
            .Throws<JobFailedException>();

        await Assert.That(exception!.Message).IsEqualTo(refusal);
        await Assert.That(exception.Message).DoesNotContain("Command 'mongorestore'");
    }

    [Test]
    public async Task Run_SystemModelRefusalAfterAFailedDeleteNotification_KeepsTheClearCacheLine()
    {
        const string refusal = "RESTORE_SYSTEM_MODEL_REFUSED: the restore of tenant 'tenant-1' was refused before the " +
                               "attach. 'System.Identity-3.8.0' (upgrade_failed): raising it did not complete.";
        const string deleteWarning = "Tenant 'tenant-1' was dropped, but the tenant-deleted notification failed (bus " +
                                     "down). The services may still hold the tenant's cached state: run ClearCache for " +
                                     "the tenant.";

        var exception = await Assert.That(async () => await RunWithEngineResultAsync(new CommandResult
                { Success = false, ExitCode = -1, Error = refusal, Output = deleteWarning }))
            .Throws<JobFailedException>();

        await Assert.That(exception!.Message).StartsWith(refusal);
        await Assert.That(exception.Message).Contains("run ClearCache for the tenant");
    }

    private const string ToolCommand =
        "mongorestore --uri mongodb://***:***@db-host.internal:27017/?authSource=admin --username system-admin-account " +
        "--archive=/var/octo/scratch/restore-1.gz --gzip --drop";

    private const string ToolCause = "gzip: invalid header";

    private static CommandResult FailedMongorestore(string error, string output = "") => new()
    {
        Success = false,
        ExitCode = 1,
        Command = ToolCommand,
        Output = output,
        Error = error
    };

    private static string MongorestoreStderr(string failedLine) =>
        "2026-01-01T10:00:00.000+0000\tpreparing collections to restore from\n" +
        $"2026-01-01T10:00:00.010+0000\t{failedLine}\n" +
        "2026-01-01T10:00:00.020+0000\t0 document(s) restored successfully. 0 document(s) failed to restore.\n";

    private static string StagedRestoreFailure(string toolStderr) =>
        "The restore of tenant 'tenant-1' failed before the existing tenant was replaced: the dump could not be " +
        $"restored into the staging database ({toolStderr}). The existing tenant 'tenant-1' was not changed.";

    private static readonly string[] Internals =
        ["--uri", "--username", "--archive", "mongodb://", "***", "db-host.internal", "system-admin-account", "/var/octo"];

    [Test]
    public async Task Run_MongorestoreFailure_ErrorNamesTheStepAndTheToolErrorText()
    {
        var exception = await Assert.That(async () => await RunWithEngineResultAsync(FailedMongorestore(
                StagedRestoreFailure(MongorestoreStderr($"Failed: {ToolCause}")))))
            .Throws<JobFailedException>();

        await Assert.That(exception!.Message).StartsWith("Restore failed in step mongorestore:");
        await Assert.That(exception.Message).Contains(ToolCause);
        await Assert.That(exception.Message).DoesNotContain("document(s)");
        await Assert.That(exception.Message).DoesNotContain("staging database");
    }

    [Test]
    public async Task Run_MongorestoreFailureWithoutAStagedRestore_ErrorNamesTheToolErrorTextNotTheCounts()
    {
        var exception = await Assert.That(async () => await RunWithEngineResultAsync(FailedMongorestore(
                MongorestoreStderr($"Failed: {ToolCause}"))))
            .Throws<JobFailedException>();

        await Assert.That(exception!.Message).StartsWith("Restore failed in step mongorestore:");
        await Assert.That(exception.Message).Contains(ToolCause);
        await Assert.That(exception.Message).DoesNotContain("document(s)");
    }

    [Test]
    public async Task Run_MongorestoreFailureOnAQuotedPathWithASpace_ErrorKeepsTheCauseAndHidesTheWholePath()
    {
        const string failedLine = "Failed: octo_tenant_1.rtEntities: error restoring from archive " +
                                  @"`C:\Users\Jane Doe\AppData\Local\Temp\octo-bot\scratch\3949.restore`: " +
                                  "error demultiplexing archive; archive io error";

        var exception = await Assert.That(async () => await RunWithEngineResultAsync(FailedMongorestore(
                StagedRestoreFailure(MongorestoreStderr(failedLine)))))
            .Throws<JobFailedException>();

        await Assert.That(exception!.Message).StartsWith("Restore failed in step mongorestore:");
        await Assert.That(exception.Message).Contains("error demultiplexing");
        foreach (var pathPart in new[] { "Jane", "Doe", "AppData", "octo-bot", "3949.restore" })
        {
            await Assert.That(exception.Message).DoesNotContain(pathPart);
        }
    }

    [Test]
    [Arguments($"Failed: {ToolCause}")]
    [Arguments("Failed: /var/octo/scratch/restore-1.gz: unexpected EOF")]
    [Arguments("Failed: error connecting to mongodb://***:***@db-host.internal:27017/?authSource=admin")]
    public async Task Run_MongorestoreFailure_ErrorCarriesNoCommandLineConnectionStringPathOrAccount(string failedLine)
    {
        var exception = await Assert.That(async () => await RunWithEngineResultAsync(FailedMongorestore(
                StagedRestoreFailure(MongorestoreStderr(failedLine)))))
            .Throws<JobFailedException>();

        foreach (var internalDetail in Internals)
        {
            await Assert.That(exception!.Message).DoesNotContain(internalDetail);
        }
    }

    [Test]
    public async Task Run_DumpUnreadableForTheModelCheck_ErrorKeepsTheRefusalAndTheCauseAndHidesPathsAndConnection()
    {
        const string archivePath = "/var/octo/scratch/restore-1.gz";
        var unreadableDump = "RESTORE_SYSTEM_MODEL_REFUSED: the restore of tenant 'tenant-1' was refused before the " +
                             "attach: the CK models of the dump could not be read for the check (" +
                             MongorestoreStderr($"Failed: octo_tenant_1.CkAttribute: error restoring from archive " +
                                                $"'{archivePath}': {ToolCause}") +
                             "error connecting to mongodb://***:***@db-host.internal:27017/?authSource=admin).";

        var exception = await Assert.That(async () => await RunWithEngineResultAsync(FailedMongorestore(unreadableDump)))
            .Throws<JobFailedException>();

        await Assert.That(exception!.Message).StartsWith("RESTORE_SYSTEM_MODEL_REFUSED:");
        await Assert.That(exception.Message).Contains(ToolCause);
        foreach (var internalDetail in Internals)
        {
            await Assert.That(exception.Message).DoesNotContain(internalDetail);
        }

        var errorLogs = _logger.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(ILogger.Log) && (LogLevel)c.GetArguments()[0]! == LogLevel.Error)
            .Select(c => c.GetArguments()[2]!.ToString()!)
            .ToList();
        await Assert.That(errorLogs.Any(l => l.Contains(archivePath) && l.Contains(ToolCause))).IsTrue();
    }

    [Test]
    public async Task Run_MongorestoreProcessDoesNotStart_ErrorCarriesNoPath()
    {
        var exception = await Assert.That(async () => await RunWithEngineResultAsync(FailedMongorestore(
                @"Failed to start process 'mongorestore': An error occurred trying to start process 'mongorestore' " +
                @"with working directory 'C:\var\octo\bin'. The system cannot find the file specified.")))
            .Throws<JobFailedException>();

        await Assert.That(exception!.Message).StartsWith("Restore failed in step mongorestore:");
        await Assert.That(exception.Message).DoesNotContain(@"C:\var");
    }

    [Test]
    public async Task Run_MongorestoreFailure_LogsTheFullDetail()
    {
        await Assert.That(async () => await RunWithEngineResultAsync(FailedMongorestore(
                StagedRestoreFailure(MongorestoreStderr($"Failed: {ToolCause}")))))
            .Throws<JobFailedException>();

        var errorLogs = _logger.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(ILogger.Log) && (LogLevel)c.GetArguments()[0]! == LogLevel.Error)
            .Select(c => c.GetArguments()[2]!.ToString()!)
            .ToList();
        await Assert.That(errorLogs.Any(l => l.Contains(ToolCommand) && l.Contains(ToolCause))).IsTrue();
    }

    [Test]
    public async Task Run_MongorestoreFailureAfterAFailedDeleteNotification_KeepsTheClearCacheLine()
    {
        const string deleteWarning = "Tenant 'tenant-1' was dropped, but the tenant-deleted notification failed (bus " +
                                     "down). The services may still hold the tenant's cached state: run ClearCache for " +
                                     "the tenant.";

        var exception = await Assert.That(async () =>
                await RunWithEngineResultAsync(FailedMongorestore(
                    StagedRestoreFailure(MongorestoreStderr($"Failed: {ToolCause}")), deleteWarning)))
            .Throws<JobFailedException>();

        await Assert.That(exception!.Message).Contains("run ClearCache for the tenant");
    }

    private async Task<RestoreRepositoryResult?> RunWithEngineResultAsync(CommandResult engineResult)
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(tempFile, "backup content");
            _systemContext.IsSystemTenantExistingAsync().Returns(true);
            _backupFileStorage.GetTusUploadFilePath("tenant-1", "abc123").Returns(tempFile);
            _systemContext.RestoreTenantAsync(
                    Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                    Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(),
                    Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>(), Arg.Any<bool>())
                .Returns(engineResult);

            return await CreateJob().Run("tenant-1", "db-1", "abc123", null, false, null, null);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Test]
    public async Task Run_SuccessfulRestore_PassesCorrectParameters()
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(tempFile, "backup content");
            _systemContext.IsSystemTenantExistingAsync().Returns(true);
            _backupFileStorage.GetTusUploadFilePath("tenant-1", "abc123").Returns(tempFile);

            var commandResult = new CommandResult { Success = true };
            _systemContext.RestoreTenantAsync(
                    Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                    Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(),
                    Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>(), Arg.Any<bool>())
                .Returns(commandResult);

            var job = CreateJob();

            await job.Run("tenant-1", "db-1", "abc123", "old-db", false, null, null);

            await _systemContext.Received(1).RestoreTenantAsync(
                "tenant-1", "db-1", tempFile, "old-db",
                true, true, TimeSpan.FromHours(1), Arg.Any<CancellationToken>());
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Test]
    public async Task Run_FailedRestore_ThrowsJobFailedException()
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(tempFile, "backup content");
            _systemContext.IsSystemTenantExistingAsync().Returns(true);
            _backupFileStorage.GetTusUploadFilePath("tenant-1", "abc123").Returns(tempFile);

            var commandResult = new CommandResult { Success = false, ExitCode = 1 };
            _systemContext.RestoreTenantAsync(
                    Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                    Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(),
                    Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>(), Arg.Any<bool>())
                .Returns(commandResult);

            var job = CreateJob();

            await Assert.That(async () => await job.Run("tenant-1", "db-1", "abc123", null, false, null, null))
                .Throws<JobFailedException>();
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Test]
    public async Task Run_UsesCorrectTusFileIdForPath()
    {
        _systemContext.IsSystemTenantExistingAsync().Returns(false);
        _backupFileStorage.GetTusUploadFilePath(Arg.Any<string>(), Arg.Any<string>()).Returns("/data/tus-uploads/myFileId");
        var job = CreateJob();

        await job.Run("tenant-1", "db-1", "myFileId", null, false, null, null);

        _backupFileStorage.Received(1).GetTusUploadFilePath("tenant-1", "myFileId");
    }

    [Test]
    public async Task Run_SuccessfulRestore_RunsThePostRestoreSecretSweep_AndReturnsSecretsToReEnter()
    {
        // AB#5539 (decision 5): after a restore the coordinator clears unknown key ids, encrypts and
        // verifies; the secrets to re-enter travel in the job result.
        var tempFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(tempFile, "backup content");
            _systemContext.IsSystemTenantExistingAsync().Returns(true);
            _backupFileStorage.GetTusUploadFilePath("tenant-1", "abc123").Returns(tempFile);
            _systemContext.RestoreTenantAsync(
                    Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                    Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(),
                    Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>(), Arg.Any<bool>())
                .Returns(new CommandResult { Success = true });

            var coordinator = Substitute.For<ISecretSweepCoordinator>();
            var sweepReport = new SecretSweepReport
            {
                TenantId = "tenant-1",
                Trigger = SecretSweepTrigger.Restore,
                Outcome = SecretSweepOutcome.Succeeded,
                SecretsToReEnter = [new SecretValueReference { CkTypeId = "T/Type", RtId = "r1", AttributePath = "Password" }]
            };
            coordinator.RunAfterRestoreAsync("tenant-1", Arg.Any<SecretSweepRunInfo?>(), Arg.Any<CancellationToken>()).Returns(sweepReport);

            var job = new RestoreRepositoryJob(_logger, _systemContext, _backupFileStorage, coordinator);

            var result = await job.Run("tenant-1", "db-1", "abc123", "other-env-db", false, null, null);

            await Assert.That(result).IsNotNull();
            await Assert.That(result!.TenantId).IsEqualTo("tenant-1");
            await Assert.That(result.SecretSweep).IsSameReferenceAs(sweepReport);
            await Assert.That(result.SecretSweep!.SecretsToReEnter.Count).IsEqualTo(1);
            Received.InOrder(() =>
            {
                _systemContext.RestoreTenantAsync("tenant-1", "db-1", tempFile, "other-env-db", true, true,
                    TimeSpan.FromHours(1), Arg.Any<CancellationToken>());
                coordinator.RunAfterRestoreAsync("tenant-1", Arg.Any<SecretSweepRunInfo?>(), Arg.Any<CancellationToken>());
            });
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Test]
    public async Task Run_FailedRestore_DoesNotRunTheSecretSweep()
    {
        var tempFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(tempFile, "backup content");
            _systemContext.IsSystemTenantExistingAsync().Returns(true);
            _backupFileStorage.GetTusUploadFilePath("tenant-1", "abc123").Returns(tempFile);
            _systemContext.RestoreTenantAsync(
                    Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                    Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(),
                    Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>(), Arg.Any<bool>())
                .Returns(new CommandResult { Success = false, ExitCode = 1 });
            var coordinator = Substitute.For<ISecretSweepCoordinator>();
            var job = new RestoreRepositoryJob(_logger, _systemContext, _backupFileStorage, coordinator);

            await Assert.That(async () => await job.Run("tenant-1", "db-1", "abc123", null, false, null, null))
                .Throws<JobFailedException>();

            await coordinator.DidNotReceiveWithAnyArgs().RunAfterRestoreAsync(default!, default, default);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Test]
    public async Task Run_WithOwnershipOverride_PassesTheOverrideToTheEngineRestore()
    {
        // AB#8672: the administrator's deliberate override must reach the engine's ownership guard.
        var tempFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(tempFile, "backup content");
            _systemContext.IsSystemTenantExistingAsync().Returns(true);
            _backupFileStorage.GetTusUploadFilePath("tenant-1", "abc123").Returns(tempFile);
            _systemContext.RestoreTenantAsync(
                    Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                    Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(),
                    Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken?>(), Arg.Any<bool>())
                .Returns(new CommandResult { Success = true });

            var job = CreateJob();

            await job.Run("tenant-1", "db-1", "abc123", null, false, true, null, null);

            await _systemContext.Received(1).RestoreTenantAsync("tenant-1", "db-1", tempFile, null, true, true,
                TimeSpan.FromHours(1), Arg.Any<CancellationToken?>(), true);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Test]
    public async Task Run_WithoutOverrideArgument_RestoresWithTheOwnershipGuardActive()
    {
        // The overload without the flag serves restore jobs enqueued before AB#8672; it never overrides.
        var tempFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(tempFile, "backup content");
            _systemContext.IsSystemTenantExistingAsync().Returns(true);
            _backupFileStorage.GetTusUploadFilePath("tenant-1", "abc123").Returns(tempFile);
            _systemContext.RestoreTenantAsync(
                    Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                    Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<bool>(),
                    Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken?>(), Arg.Any<bool>())
                .Returns(new CommandResult { Success = true });

            var job = CreateJob();

            await job.Run("tenant-1", "db-1", "abc123", null, false, null, null);

            await _systemContext.Received(1).RestoreTenantAsync("tenant-1", "db-1", tempFile, null, true, true,
                TimeSpan.FromHours(1), Arg.Any<CancellationToken?>(), false);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }
}
