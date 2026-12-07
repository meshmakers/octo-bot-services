using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Hangfire.Storage;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Backend.BotServices.Consumers;
using Meshmakers.Octo.Backend.Jobs.Commands;
using Meshmakers.Octo.Backend.Jobs.Jobs;
using Meshmakers.Octo.Common.DistributionEventHub.Consumers;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Common.DistributionEventHub.Payloads;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.Core;

namespace Meshmakers.Octo.Backend.Jobs.Tests.Jobs;

/// <summary>
///     The bot names the caller of an RT import (and of an export) by the client id of its token, never by its
///     <c>sub</c>: the consumer enqueues <c>ImportRtCommandRequest.InitiatedByClientId</c>, the job hands it to the
///     engine (<see cref="RtImportCallerContext.ClientId" />) and its own log line names it. A message or job without one
///     (older producer, queued before the client id was passed) names the client <c>none</c>.
/// </summary>
public class ImportRtClientIdTests
{
    private const string UserSub = "65f0c0ffee65f0c0ffee1046";

    private readonly CapturingLogger _logger = new();
    private readonly ISystemContext _systemContext = Substitute.For<ISystemContext>();
    private readonly IDistributedCacheService _cacheService = Substitute.For<IDistributedCacheService>();
    private readonly IImportRtModelCommand _importRtModelCommand = Substitute.For<IImportRtModelCommand>();
    private readonly ITenantRepository _tenantRepository = Substitute.For<ITenantRepository>();
    private readonly IBackgroundJobClient _jobs = Substitute.For<IBackgroundJobClient>();

    private ImportModelJob CreateJob(RtImportBlueprintLockSummary? summary = null)
    {
        _importRtModelCommand.BlueprintLockSummary.Returns(summary ?? RtImportBlueprintLockSummary.Empty);
        _systemContext.FindTenantRepositoryAsync("tenant-1").Returns(_tenantRepository);
        _cacheService.GetCacheStreamByIdAsync("tenant-1", "key-1").Returns(new CacheStream
        {
            Stream = new MemoryStream("{}"u8.ToArray()), ContentType = "application/json", FileName = "rt.json"
        });
        return new ImportModelJob(_logger, _systemContext, _cacheService, Substitute.For<ICompressionService>(),
            Substitute.For<IImportCkModelCommand>(), _importRtModelCommand);
    }

    private Task ReceivedCaller(Func<RtImportCallerContext, bool> predicate) =>
        _importRtModelCommand.Received(1).ImportAsCallerAsync(_tenantRepository, Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<ImportStrategy>(), Arg.Is<RtImportCallerContext>(c => predicate(c)),
            Arg.Any<CancellationToken?>(), Arg.Any<RtImportBlankingPolicy>(),
            Arg.Any<IReadOnlyCollection<RtImportBlankingConfirmation>?>());

    [Test]
    public async Task Job_PassesTheClientIdToTheEngine()
    {
        await CreateJob().ImportRtAsync("tenant-1", ImportStrategy.Upsert, "key-1", UserSub, RtPrincipalKind.Client,
            ["DataModelManagement"], "ci-deploy", null);

        await ReceivedCaller(c => c.ClientId == "ci-deploy" && c.SubjectId == UserSub);
    }

    [Test]
    public async Task JobEnqueuedBeforeTheClientId_RunsWithoutOne()
    {
        await CreateJob().ImportRtAsync("tenant-1", ImportStrategy.Upsert, "key-1", UserSub, RtPrincipalKind.Client,
            ["DataModelManagement"], null);

        await ReceivedCaller(c => c.ClientId == null);
    }

    [Test]
    public async Task Job_ForgedClientId_IsDroppedByTheEnginesRule()
    {
        await CreateJob().ImportRtAsync("tenant-1", ImportStrategy.Upsert, "key-1", UserSub, RtPrincipalKind.Client,
            [], "evil'\nforged line", null);

        await ReceivedCaller(c => c.ClientId == null);
    }

    [Test]
    public async Task Job_LockSummaryLine_NamesTheClient_NeverTheSub()
    {
        await CreateJob(new RtImportBlueprintLockSummary(2, 1, 0)).ImportRtAsync("tenant-1", ImportStrategy.Upsert,
            "key-1", UserSub, RtPrincipalKind.Interactive, ["Reader"], "octo-studio", null);

        var warning = _logger.Entries.Single(e => e.Level == LogLevel.Warning);
        await Assert.That(warning.Message).Contains("by client 'octo-studio'");
        foreach (var entry in _logger.Entries)
        {
            await Assert.That(entry.Message).DoesNotContain(UserSub);
        }
    }

    [Test]
    public async Task Consumer_EnqueuesTheClientId_AndItSurvivesTheHangfireRoundTrip()
    {
        _jobs.Create(Arg.Any<Job>(), Arg.Any<IState>()).Returns("job-1");
        var context = Substitute.For<IDistributedContext<ImportRtCommandRequest>>();
        context.Message.Returns(new ImportRtCommandRequest("tenant-1", ImportStrategy.Upsert, "cache-key")
        {
            InitiatedBySubjectId = UserSub, InitiatedByClientId = "ci-deploy", InitiatedByRoleNames = []
        });

        await new ModelCommandsConsumer(_jobs).ConsumeAsync(context);

        var job = (Job)_jobs.ReceivedCalls().Single(c => c.GetMethodInfo().Name == nameof(IBackgroundJobClient.Create))
            .GetArguments()[0]!;
        var back = InvocationData.SerializeJob(job).DeserializeJob();
        var parameters = back.Method.GetParameters();
        var clientIndex = Array.FindIndex(parameters, p => p.Name == "initiatedByClientId");
        await Assert.That(clientIndex).IsGreaterThanOrEqualTo(0);
        await Assert.That(back.Args[clientIndex]).IsEqualTo("ci-deploy");
    }

    [Test]
    public async Task Consumer_MessageOfAnOlderProducer_EnqueuesNoClientId()
    {
        _jobs.Create(Arg.Any<Job>(), Arg.Any<IState>()).Returns("job-1");
        var context = Substitute.For<IDistributedContext<ImportRtCommandRequest>>();
        context.Message.Returns(new ImportRtCommandRequest("tenant-1", ImportStrategy.Upsert, "cache-key")
        {
            InitiatedBySubjectId = UserSub
        });

        await new ModelCommandsConsumer(_jobs).ConsumeAsync(context);

        var job = (Job)_jobs.ReceivedCalls().Single(c => c.GetMethodInfo().Name == nameof(IBackgroundJobClient.Create))
            .GetArguments()[0]!;
        var clientIndex = Array.FindIndex(job.Method.GetParameters(), p => p.Name == "initiatedByClientId");
        await Assert.That(job.Args[clientIndex]).IsNull();
    }

    [Test]
    public async Task ExportCaller_CarriesTheClientId_NeverDerivedFromTheSub()
    {
        var context = ExportCallerContext.Require("tenant-1", "query", UserSub, ["Reader"], "octo-studio");
        var withoutClient = ExportCallerContext.Require("tenant-1", "query", UserSub, ["Reader"]);

        await Assert.That(context.ClientId).IsEqualTo("octo-studio");
        await Assert.That(withoutClient.ClientId).IsNull();
    }

    [Test]
    public async Task ExportJobs_PreparationLines_NameTheClient_NeverTheSub()
    {
        var logger = new ExportLogger();
        var byQuery = Substitute.For<IExportRtModelByQueryCommand>();
        var byDeepGraph = Substitute.For<IExportRtModelByDeepGraphCommand>();
        // Stop after the preparation line: the export itself is not under test here.
        byQuery.ExportAsync(Arg.Any<string>(), Arg.Any<OctoObjectId>(), Arg.Any<RtSecurityContext>(), Arg.Any<string>(),
                Arg.Any<CancellationToken?>())
            .Returns<Task>(_ => throw new InvalidOperationException("stop"));
        byDeepGraph.ExportAsync(Arg.Any<string>(), Arg.Any<ExportRtByDeepGraphCommandRequest>(),
                Arg.Any<RtSecurityContext>(), Arg.Any<string>(), Arg.Any<CancellationToken?>())
            .Returns<Task>(_ => throw new InvalidOperationException("stop"));
        var job = new ExportModelJob(logger, _cacheService, Substitute.For<ICompressionService>(), byQuery, byDeepGraph);

        await Assert.That(async () => await job.ExportRtModelByQueryAsync(
            new ExportRtByQueryCommandRequest("tenant-1", OctoObjectId.GenerateNewId())
            {
                InitiatedBySubjectId = UserSub, InitiatedByRoleNames = ["Reader"], InitiatedByClientId = "octo-studio"
            }, null)).Throws<InvalidOperationException>();
        await Assert.That(async () => await job.ExportRtModelByDeepGraphAsync(
            new ExportRtByDeepGraphCommandRequest("tenant-1", [OctoObjectId.GenerateNewId()],
                new RtCkId<CkTypeId>("System/Entity"))
            {
                InitiatedBySubjectId = UserSub, InitiatedByRoleNames = ["Reader"], InitiatedByClientId = "octo-studio"
            }, null)).Throws<InvalidOperationException>();

        await Assert.That(logger.Messages.Count(m => m.Contains("for client 'octo-studio'"))).IsEqualTo(2);
        foreach (var message in logger.Messages)
        {
            await Assert.That(message).DoesNotContain(UserSub);
        }
    }

    private sealed class ExportLogger : ILogger<ExportModelJob>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }

    private sealed class CapturingLogger : ILogger<ImportModelJob>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
    }
}
