using System.Security.Cryptography;
using Meshmakers.Octo.Backend.Jobs.Jobs;
using Meshmakers.Octo.Backend.Jobs.Secrets;
using Meshmakers.Octo.Backend.Jobs.Services;
using Meshmakers.Octo.Backend.Jobs.Tests.Secrets;
using Meshmakers.Octo.Backend.Jobs.Tests.Services;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;
using Meshmakers.Octo.Runtime.Contracts.Secrets;
using Meshmakers.Octo.Services.ArtifactStorage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Meshmakers.Octo.Backend.Jobs.Tests.Jobs;

/// <summary>
///     AB#5559 — restore of a run's pre-sweep dump: decrypted from the artifact store, restored with mongorestore
///     into the same tenant, followed by a Verify; deleted dumps, foreign runs and missing keys restore nothing.
/// </summary>
public class PreSweepDumpRestoreJobTests : ArtifactStoreJobTestBase
{
    private RestorePreSweepDumpJob CreateRestoreJob(IBotArtifactStorage? storage = null)
    {
        return new RestorePreSweepDumpJob(Substitute.For<ILogger<RestorePreSweepDumpJob>>(), _systemContext, _runs,
            storage ?? _env.Storage, _files, _coordinator);
    }

    [Test]
    public async Task PreSweepDump_IsEncryptedIntoTheStore_AndTheRestoreJobRestoresTheOriginalDump()
    {
        var report = await CreateRealCoordinator().SweepTenantAsync(Tenant, SecretSweepMode.Encrypt,
            SecretSweepTrigger.Manual, new SecretSweepRunInfo("run-1", "alice"), CancellationToken.None);

        await Assert.That(report.Outcome).IsEqualTo(SecretSweepOutcome.Succeeded);
        var fileName = report.BackupFileName!;
        await Assert.That(fileName).StartsWith("tenant-1-");
        await Assert.That(fileName).EndsWith(PreSweepDumps.FileSuffix);
        // Stored encrypted only - never the plaintext dump - and no scratch copy left behind.
        var raw = await _env.ReadStoredAsync(ArtifactCategories.Presweep, Tenant, fileName);
        await Assert.That(System.Text.Encoding.ASCII.GetString(raw, 0, 8)).IsEqualTo(SecretFileFormat.Magic);
        await Assert.That(Directory.EnumerateFiles(_env.ScratchDirectory).Any()).IsFalse();
        var run = (await _runs.GetRunsAsync(Tenant)).Single();
        await Assert.That(run.Dump!.FileName).IsEqualTo(fileName);
        await Assert.That(run.Dump.SizeBytes).IsEqualTo(raw.LongLength);

        var restores = CaptureRestores();
        var result = await CreateRestoreJob().Run(Tenant, "run-1", "alice", null, null);

        await Assert.That(restores.Count).IsEqualTo(1);
        await Assert.That(restores[0].Database).IsEqualTo("tenant1db");
        await Assert.That(restores[0].Source).IsEqualTo("tenant1db");
        await Assert.That(restores[0].Content.SequenceEqual(_dump)).IsTrue();
        await Assert.That(result!.FileName).IsEqualTo(fileName);
        await Assert.That(result.SecretSweep!.RemainingLegacyValues).IsEqualTo(2);
        await _coordinator.Received(1).SweepTenantAsync(Tenant, SecretSweepMode.Verify, SecretSweepTrigger.Restore,
            Arg.Is<SecretSweepRunInfo?>(i => i!.TriggeredBy == "alice"), Arg.Any<CancellationToken>());
        await Assert.That(Directory.EnumerateFiles(_env.ScratchDirectory).Any()).IsFalse();
    }

    [Test]
    public async Task RestoreJob_TenantNotificationFailed_ReturnsTheClearCacheWarningInTheResult()
    {
        await CreateRealCoordinator().SweepTenantAsync(Tenant, SecretSweepMode.Encrypt, SecretSweepTrigger.Manual,
            new SecretSweepRunInfo("run-n"), CancellationToken.None);
        const string warning = "Tenant 'tenant-1' was restored and attached to database 'tenant1db', but the " +
                               "tenant-created notification failed (bus down). The services have not set the tenant " +
                               "up: run ClearCache for the tenant.";
        CaptureRestores(() => new CommandResult
            { Success = true, TenantCreatedNotificationFailed = true, Output = warning });

        var result = await CreateRestoreJob().Run(Tenant, "run-n", null, null, null);

        await Assert.That(result!.NotificationWarnings).IsEquivalentTo(new[] { warning });
    }

    [Test]
    public async Task RestoreJob_SystemModelRefusal_FailsWithTheEngineMessage_AndRunsNoVerify()
    {
        await CreateRealCoordinator().SweepTenantAsync(Tenant, SecretSweepMode.Encrypt, SecretSweepTrigger.Manual,
            new SecretSweepRunInfo("run-s"), CancellationToken.None);
        const string refusal = "RESTORE_SYSTEM_MODEL_REFUSED: the restore of tenant 'tenant-1' was refused before the " +
                               "attach. 'System.Identity-3.99.0' (unknown_version): the CK catalog does not publish " +
                               "version 3.99.0 of 'System.Identity'. The tenant was not attached.";
        CaptureRestores(() => CommandResult.Failure(refusal));

        var failure = await Assert.That(async () => await CreateRestoreJob().Run(Tenant, "run-s", null, null, null))
            .Throws<JobFailedException>();

        await Assert.That(failure!.Message).StartsWith("RESTORE_SYSTEM_MODEL_REFUSED:");
        await Assert.That(failure.Message).Contains("'System.Identity-3.99.0' (unknown_version)");
        await _coordinator.DidNotReceive().SweepTenantAsync(Tenant, SecretSweepMode.Verify,
            Arg.Any<SecretSweepTrigger>(), Arg.Any<SecretSweepRunInfo?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RestoreJob_VerifyThrowsAfterAFailedNotification_TheJobErrorNamesClearCache()
    {
        await CreateRealCoordinator().SweepTenantAsync(Tenant, SecretSweepMode.Encrypt, SecretSweepTrigger.Manual,
            new SecretSweepRunInfo("run-v"), CancellationToken.None);
        CaptureRestores(() => new CommandResult
        {
            Success = true, TenantCreatedNotificationFailed = true,
            Output = "Tenant 'tenant-1' was restored, but the tenant-created notification failed (bus down): run " +
                     "ClearCache for the tenant."
        });
        _coordinator.SweepTenantAsync(Tenant, SecretSweepMode.Verify, Arg.Any<SecretSweepTrigger>(),
                Arg.Any<SecretSweepRunInfo?>(), Arg.Any<CancellationToken>())
            .Returns<SecretSweepReport>(_ => throw new InvalidOperationException("verify failed (test)"));

        var failure = await Assert.That(async () => await CreateRestoreJob().Run(Tenant, "run-v", null, null, null))
            .Throws<JobFailedException>();

        await Assert.That(failure!.Message).StartsWith("Restore failed: internal error, see the service log");
        await Assert.That(failure.Message).DoesNotContain("verify failed (test)");
        await Assert.That(failure.Message).Contains("run ClearCache for the tenant");
    }

    [Test]
    public async Task AbuseCase2_NotificationWarningNamingTheBusAccountAfterAFailedVerify_ErrorHidesTheAccount()
    {
        await CreateRealCoordinator().SweepTenantAsync(Tenant, SecretSweepMode.Encrypt, SecretSweepTrigger.Manual,
            new SecretSweepRunInfo("run-a"), CancellationToken.None);
        CaptureRestores(() => new CommandResult
        {
            Success = true, TenantCreatedNotificationFailed = true,
            Output = "Tenant 'tenant-1' was restored and attached to database 'tenant1db', but the tenant-created " +
                     "notification failed (ACCESS_REFUSED - Login was refused using authentication mechanism PLAIN " +
                     "for octo-bus-account). The services have not set the tenant up: run ClearCache for the tenant."
        });
        _coordinator.SweepTenantAsync(Tenant, SecretSweepMode.Verify, Arg.Any<SecretSweepTrigger>(),
                Arg.Any<SecretSweepRunInfo?>(), Arg.Any<CancellationToken>())
            .Returns<SecretSweepReport>(_ => throw new InvalidOperationException("verify failed (test)"));

        var failure = await Assert.That(async () => await CreateRestoreJob().Run(Tenant, "run-a", null, null, null))
            .Throws<JobFailedException>();

        await Assert.That(failure!.Message).Contains("tenant-created notification failed");
        await Assert.That(failure.Message).Contains("run ClearCache for the tenant");
        foreach (var internalDetail in new[] { "octo-bus-account", "ACCESS_REFUSED", "PLAIN", "tenant1db" })
        {
            await Assert.That(failure.Message).DoesNotContain(internalDetail);
        }
    }

    [Test]
    public async Task AbuseCase5_ArtifactStoreErrorNamingAPath_ErrorIsTheInternalError()
    {
        await CreateRealCoordinator().SweepTenantAsync(Tenant, SecretSweepMode.Encrypt, SecretSweepTrigger.Manual,
            new SecretSweepRunInfo("run-io"), CancellationToken.None);
        var storage = Substitute.For<IBotArtifactStorage>();
        storage.CreateScratchFilePath(Arg.Any<string>()).Returns(Path.Combine(_env.ScratchDirectory, "x.restore"));
        storage.TryWritePlainToFileAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns<bool>(_ => throw new IOException(
                "Could not find a part of the path '/var/octo/artifacts/presweep/tenant-1/dump.octoenc'."));

        var failure = await Assert.That(async () =>
                await CreateRestoreJob(storage).Run(Tenant, "run-io", null, null, null))
            .Throws<JobFailedException>();

        await Assert.That(failure!.Message).IsEqualTo("Restore failed: internal error, see the service log");
    }

    [Test]
    public async Task RestoreJob_MongorestoreFails_ErrorNamesTheStepAndCarriesNoCommandLinePathOrAccount()
    {
        await CreateRealCoordinator().SweepTenantAsync(Tenant, SecretSweepMode.Encrypt, SecretSweepTrigger.Manual,
            new SecretSweepRunInfo("run-f"), CancellationToken.None);
        CaptureRestores(() => new CommandResult
        {
            Success = false,
            ExitCode = 1,
            Command = "mongorestore --uri=mongodb://***:***@db-host.internal:27017/ --username=system-admin-account " +
                      "--archive=/var/octo/scratch/presweep-1.restore --gzip --drop",
            Error = "2026-01-01T10:00:00.010+0000\tFailed: error restoring from archive " +
                    "/var/octo/scratch/presweep-1.restore: authentication failed for system-admin-account\n"
        });

        var failure = await Assert.That(async () => await CreateRestoreJob().Run(Tenant, "run-f", null, null, null))
            .Throws<JobFailedException>();

        await Assert.That(failure!.Message).StartsWith("Restore failed in step mongorestore:");
        await Assert.That(failure.Message).Contains("authentication failed");
        foreach (var internalDetail in new[]
                     { "--uri", "--username", "--archive", "mongodb://", "db-host.internal", "system-admin-account", "/var/octo" })
        {
            await Assert.That(failure.Message).DoesNotContain(internalDetail);
        }
    }

    [Test]
    public async Task RestoreJob_VerifyThrowsAfterANotificationWarningNamingAUriAndAPath_TheJobErrorHidesThem()
    {
        await CreateRealCoordinator().SweepTenantAsync(Tenant, SecretSweepMode.Encrypt, SecretSweepTrigger.Manual,
            new SecretSweepRunInfo("run-w"), CancellationToken.None);
        CaptureRestores(() => new CommandResult
        {
            Success = true, TenantCreatedNotificationFailed = true,
            Output = "Tenant 'tenant-1' was restored, but the tenant-created notification failed " +
                     "(amqp://bus-user:bus-pass@rabbit.internal:5672/octo unreachable, see /var/octo/logs/bus.log): " +
                     "run ClearCache for the tenant."
        });
        _coordinator.SweepTenantAsync(Tenant, SecretSweepMode.Verify, Arg.Any<SecretSweepTrigger>(),
                Arg.Any<SecretSweepRunInfo?>(), Arg.Any<CancellationToken>())
            .Returns<SecretSweepReport>(_ => throw new InvalidOperationException("verify failed (test)"));

        var failure = await Assert.That(async () => await CreateRestoreJob().Run(Tenant, "run-w", null, null, null))
            .Throws<JobFailedException>();

        await Assert.That(failure!.Message).Contains("run ClearCache for the tenant");
        foreach (var internalDetail in new[] { "amqp://", "bus-user", "bus-pass", "rabbit.internal", "/var/octo" })
        {
            await Assert.That(failure.Message).DoesNotContain(internalDetail);
        }
    }

    [Test]
    public async Task RestoreJob_AllNotificationsPublished_HasNoNotificationWarnings()
    {
        await CreateRealCoordinator().SweepTenantAsync(Tenant, SecretSweepMode.Encrypt, SecretSweepTrigger.Manual,
            new SecretSweepRunInfo("run-p"), CancellationToken.None);
        CaptureRestores();

        var result = await CreateRestoreJob().Run(Tenant, "run-p", null, null, null);

        await Assert.That(result!.NotificationWarnings).IsEmpty();
    }

    [Test]
    public async Task RestoreJob_DeletedDump_FailsWithoutRestoring()
    {
        await _runs.UpsertAsync(Tenant, new SecretSweepRunDto
        {
            RunId = "run-2",
            Dump = new SecretSweepDumpDto { FileName = "x.presweep.octoenc", DeletedAt = DateTime.UtcNow }
        });
        var restores = CaptureRestores();

        await Assert.That(async () => await CreateRestoreJob().Run(Tenant, "run-2", null, null, null))
            .Throws<JobFailedException>();
        await Assert.That(restores).IsEmpty();
    }

    [Test]
    public async Task RestoreJob_RunOfAnotherTenant_IsNotFound()
    {
        await CreateRealCoordinator().SweepTenantAsync(Tenant, SecretSweepMode.Encrypt, SecretSweepTrigger.Manual,
            new SecretSweepRunInfo("run-3"), CancellationToken.None);
        var restores = CaptureRestores();

        await Assert.That(async () => await CreateRestoreJob().Run("tenant-2", "run-3", null, null, null))
            .Throws<JobFailedException>();
        await Assert.That(restores).IsEmpty();
    }

    [Test]
    public async Task RestoreJob_KeyRemovedFromTheRing_FailsWithDumpKeyMissing_AndRestoresNothing()
    {
        await CreateRealCoordinator().SweepTenantAsync(Tenant, SecretSweepMode.Encrypt, SecretSweepTrigger.Manual,
            new SecretSweepRunInfo("run-4"), CancellationToken.None);
        var rotated = _env.CreateStorage(ArtifactTestEnvironment.CreateProtector(
            new Dictionary<string, byte[]> { ["k2"] = RandomNumberGenerator.GetBytes(32) }, "k2"));
        var restores = CaptureRestores();

        var error = await Assert.That(async () => await CreateRestoreJob(rotated).Run(Tenant, "run-4", null, null,
            null)).Throws<JobFailedException>();

        await Assert.That(error!.Message).Contains("DumpKeyMissing");
        await Assert.That(restores).IsEmpty();
        await Assert.That(Directory.EnumerateFiles(_env.ScratchDirectory).Any()).IsFalse();
    }

    [Test]
    public async Task DumpKeyMissingMarker_ReachesTheJobErrorUnchangedThroughRun()
    {
        await CreateRealCoordinator().SweepTenantAsync(Tenant, SecretSweepMode.Encrypt, SecretSweepTrigger.Manual,
            new SecretSweepRunInfo("run-k"), CancellationToken.None);
        var dumpFileName = (await _runs.GetRunsAsync(Tenant)).Single(r => r.RunId == "run-k").Dump!.FileName;
        var rotated = _env.CreateStorage(ArtifactTestEnvironment.CreateProtector(
            new Dictionary<string, byte[]> { ["k2"] = RandomNumberGenerator.GetBytes(32) }, "k2"));

        var error = await Assert.That(async () => await CreateRestoreJob(rotated).Run(Tenant, "run-k", null, null,
            null)).Throws<JobFailedException>();

        await Assert.That(error!.Message).IsEqualTo(
            $"The pre-sweep dump '{dumpFileName}' is encrypted with key id 'k1', which is not in the key ring " +
            "(DumpKeyMissing). Add the key to SecretEncryption:Keys to restore it.");
    }

    [Test]
    public async Task RestoreJob_LegacyLocalDump_IsRestoredFromTheDisk()
    {
        var legacy = _env.WriteFile("t.presweep.tar.gz", _dump);
        _files.GetSecretBackupFilePath(Tenant, "t.presweep.tar.gz").Returns(legacy);
        await _runs.UpsertAsync(Tenant, new SecretSweepRunDto
        {
            RunId = "run-5", Dump = new SecretSweepDumpDto { FileName = "t.presweep.tar.gz" }
        });
        var restores = CaptureRestores();

        await CreateRestoreJob().Run(Tenant, "run-5", null, null, null);

        await Assert.That(restores.Single().Content.SequenceEqual(_dump)).IsTrue();
    }
}
