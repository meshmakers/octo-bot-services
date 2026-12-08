using Meshmakers.Octo.Backend.Jobs.Jobs;
using Meshmakers.Octo.Backend.Jobs.Services;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Meshmakers.Octo.Backend.Jobs.Tests.Jobs;

public class DumpRepositoryJobTests
{
    private readonly ILogger<DumpRepositoryJob> _logger = Substitute.For<ILogger<DumpRepositoryJob>>();
    private readonly ISystemContext _systemContext = Substitute.For<ISystemContext>();
    private readonly IBackupFileStorageService _backupFileStorage = Substitute.For<IBackupFileStorageService>();

    private DumpRepositoryJob CreateJob()
    {
        return new DumpRepositoryJob(_logger, _systemContext, _backupFileStorage);
    }

    [Test]
    public async Task Run_SystemTenantDoesNotExist_ReturnsNull()
    {
        _systemContext.IsSystemTenantExistingAsync().Returns(false);
        var job = CreateJob();

        var result = await job.Run("tenant-1", false, null);

        await Assert.That(result).IsNull();
    }

    [Test]
    public async Task Run_TenantContextNotFound_FailsWithAnInternalError()
    {
        _systemContext.IsSystemTenantExistingAsync().Returns(true);
        _systemContext.FindTenantContextAsync("tenant-1").Returns((ITenantContext)null!);
        var job = CreateJob();

        await Assert.That(async () => await job.Run("tenant-1", false, null))
            .Throws<JobFailedException>().WithMessage("Dump failed: internal error, see the service log");
    }

    [Test]
    public async Task Run_SuccessfulDump_ReturnsFilePath()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dump-test-{Guid.NewGuid():N}");
        try
        {
            var expectedPath = Path.Combine(tempDir, "tenant-1", "tenant-1-20260219-120000-abcd1234.tar.gz");

            var tenantContext = Substitute.For<ITenantContext>();
            _systemContext.IsSystemTenantExistingAsync().Returns(true);
            _systemContext.FindTenantContextAsync("tenant-1").Returns(tenantContext);

            _backupFileStorage.GenerateDumpFileName("tenant-1").Returns("tenant-1-20260219-120000-abcd1234.tar.gz");
            _backupFileStorage.GetDumpFilePath("tenant-1", "tenant-1-20260219-120000-abcd1234.tar.gz")
                .Returns(expectedPath);

            var commandResult = new CommandResult { Success = true };
            _systemContext.BackupTenantAsync("tenant-1", expectedPath,
                timeout: TimeSpan.FromHours(1)).Returns(commandResult);

            var job = CreateJob();

            var result = await job.Run("tenant-1", false, null);

            await Assert.That(result).IsEqualTo(expectedPath);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Test]
    public async Task Run_FailedDump_ThrowsJobFailedException()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dump-test-{Guid.NewGuid():N}");
        try
        {
            var dumpPath = Path.Combine(tempDir, "tenant-1", "dump.tar.gz");

            var tenantContext = Substitute.For<ITenantContext>();
            _systemContext.IsSystemTenantExistingAsync().Returns(true);
            _systemContext.FindTenantContextAsync("tenant-1").Returns(tenantContext);

            _backupFileStorage.GenerateDumpFileName("tenant-1").Returns("dump.tar.gz");
            _backupFileStorage.GetDumpFilePath("tenant-1", "dump.tar.gz").Returns(dumpPath);

            var commandResult = new CommandResult { Success = false, ExitCode = 1 };
            _systemContext.BackupTenantAsync("tenant-1", dumpPath,
                timeout: TimeSpan.FromHours(1)).Returns(commandResult);

            var job = CreateJob();

            await Assert.That(async () => await job.Run("tenant-1", false, null))
                .Throws<JobFailedException>();
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Test]
    public async Task Run_FailedMongodump_ErrorNamesTheStepAndTheToolErrorTextOnly()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dump-test-{Guid.NewGuid():N}");
        try
        {
            var dumpPath = Path.Combine(tempDir, "tenant-1", "dump.tar.gz");

            var tenantContext = Substitute.For<ITenantContext>();
            _systemContext.IsSystemTenantExistingAsync().Returns(true);
            _systemContext.FindTenantContextAsync("tenant-1").Returns(tenantContext);

            _backupFileStorage.GenerateDumpFileName("tenant-1").Returns("dump.tar.gz");
            _backupFileStorage.GetDumpFilePath("tenant-1", "dump.tar.gz").Returns(dumpPath);

            var commandResult = new CommandResult
            {
                Success = false,
                ExitCode = 1,
                Command = "mongodump --uri mongodb://***:***@db-host.internal:27017/?authSource=admin " +
                          "--username system-admin-account --archive=/var/octo/dumps/dump.tar.gz --gzip",
                Error = "2026-01-01T10:00:00.000+0000\tFailed: error writing data for collection: disk full"
            };
            _systemContext.BackupTenantAsync("tenant-1", dumpPath,
                timeout: TimeSpan.FromHours(1)).Returns(commandResult);

            var exception = await Assert.That(async () => await CreateJob().Run("tenant-1", false, null))
                .Throws<JobFailedException>();

            await Assert.That(exception!.Message).StartsWith("Dump failed in step mongodump:");
            await Assert.That(exception.Message).Contains("disk full");
            foreach (var internalDetail in new[]
                         { "--uri", "--username", "mongodb://", "db-host.internal", "system-admin-account", "/var/octo" })
            {
                await Assert.That(exception.Message).DoesNotContain(internalDetail);
            }

            var errorLogs = _logger.ReceivedCalls()
                .Where(c => c.GetMethodInfo().Name == nameof(ILogger.Log) &&
                            (LogLevel)c.GetArguments()[0]! == LogLevel.Error)
                .Select(c => c.GetArguments()[2]!.ToString()!)
                .ToList();
            await Assert.That(errorLogs.Any(l => l.Contains(commandResult.Command) && l.Contains("disk full")))
                .IsTrue();
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Test]
    public async Task AbuseCase5_UnexpectedExceptionNamingAPath_ErrorIsTheInternalErrorAndTheLogKeepsIt()
    {
        const string dumpDirectory = "/var/octo/dumps/tenant-1";
        var tempDir = Path.Combine(Path.GetTempPath(), $"dump-test-{Guid.NewGuid():N}");
        try
        {
            var dumpPath = Path.Combine(tempDir, "tenant-1", "dump.tar.gz");
            _systemContext.IsSystemTenantExistingAsync().Returns(true);
            _systemContext.FindTenantContextAsync("tenant-1").Returns(Substitute.For<ITenantContext>());
            _backupFileStorage.GenerateDumpFileName("tenant-1").Returns("dump.tar.gz");
            _backupFileStorage.GetDumpFilePath("tenant-1", "dump.tar.gz").Returns(dumpPath);
            _systemContext.BackupTenantAsync("tenant-1", dumpPath, timeout: TimeSpan.FromHours(1))
                .Returns<CommandResult>(_ =>
                    throw new UnauthorizedAccessException($"Access to the path '{dumpDirectory}' is denied."));

            var exception = await Assert.That(async () => await CreateJob().Run("tenant-1", false, null))
                .Throws<JobFailedException>();

            await Assert.That(exception!.Message).IsEqualTo("Dump failed: internal error, see the service log");
            await Assert.That(_logger.ReceivedCalls().Any(c =>
                c.GetMethodInfo().Name == nameof(ILogger.Log) && (LogLevel)c.GetArguments()[0]! == LogLevel.Error &&
                c.GetArguments()[3] is UnauthorizedAccessException e && e.Message.Contains(dumpDirectory))).IsTrue();
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Test]
    public async Task Run_GeneratesFileNameFromService()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dump-test-{Guid.NewGuid():N}");
        try
        {
            var dumpPath = Path.Combine(tempDir, "tenant-1", "dump.tar.gz");

            var tenantContext = Substitute.For<ITenantContext>();
            _systemContext.IsSystemTenantExistingAsync().Returns(true);
            _systemContext.FindTenantContextAsync("tenant-1").Returns(tenantContext);

            _backupFileStorage.GenerateDumpFileName("tenant-1").Returns("dump.tar.gz");
            _backupFileStorage.GetDumpFilePath("tenant-1", "dump.tar.gz").Returns(dumpPath);

            var commandResult = new CommandResult { Success = true };
            _systemContext.BackupTenantAsync(Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<bool>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken?>()).Returns(commandResult);

            var job = CreateJob();

            await job.Run("tenant-1", false, null);

            _backupFileStorage.Received(1).GenerateDumpFileName("tenant-1");
            _backupFileStorage.Received(1).GetDumpFilePath("tenant-1", "dump.tar.gz");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Test]
    public async Task Run_PassesCorrectFilePathToBackup()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dump-test-{Guid.NewGuid():N}");
        try
        {
            var dumpPath = Path.Combine(tempDir, "tenant-1", "dump.tar.gz");

            var tenantContext = Substitute.For<ITenantContext>();
            _systemContext.IsSystemTenantExistingAsync().Returns(true);
            _systemContext.FindTenantContextAsync("tenant-1").Returns(tenantContext);

            _backupFileStorage.GenerateDumpFileName("tenant-1").Returns("dump.tar.gz");
            _backupFileStorage.GetDumpFilePath("tenant-1", "dump.tar.gz").Returns(dumpPath);

            var commandResult = new CommandResult { Success = true };
            _systemContext.BackupTenantAsync(Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<bool>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken?>()).Returns(commandResult);

            var job = CreateJob();

            await job.Run("tenant-1", false, null);

            await _systemContext.Received(1).BackupTenantAsync("tenant-1", dumpPath,
                Arg.Any<bool>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken?>());
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }
}
