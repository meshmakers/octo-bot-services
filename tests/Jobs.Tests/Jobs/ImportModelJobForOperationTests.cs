using System.Reflection;
using Hangfire;
using Hangfire.Common;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Backend.Jobs.Commands;
using Meshmakers.Octo.Backend.Jobs.Jobs;
using Meshmakers.Octo.Backend.Jobs.Jobs.Operations;
using Meshmakers.Octo.Backend.Jobs.Tests.Methods;
using Meshmakers.Octo.Common.DistributionEventHub.Payloads;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meshmakers.Octo.Backend.Jobs.Tests.Jobs;

/// <summary>
///     AB#10950: the variants of <see cref="IImportModelJob" /> for the import methods run at most once (no automatic
///     retry, a second start and a start after the operation ended import nothing) and leave no cache entry, whatever the
///     outcome.
/// </summary>
public class ImportModelJobForOperationTests
{
    private const string Tenant = "tenant-1";
    private const string OperationId = "op-1";

    private readonly IDistributedCacheService _cache = Substitute.For<IDistributedCacheService>();
    private readonly IImportCkModelCommand _importCk = Substitute.For<IImportCkModelCommand>();
    private readonly IImportRtModelCommand _importRt = Substitute.For<IImportRtModelCommand>();
    private readonly IDumpOperationGate _gate = Substitute.For<IDumpOperationGate>();

    public ImportModelJobForOperationTests()
    {
        _gate.IsOperationOpenAsync(Tenant, OperationId, Arg.Any<CancellationToken>()).Returns(true);
    }

    [Test]
    [Arguments(nameof(IImportModelJob.ImportCkForOperationAsync))]
    [Arguments(nameof(IImportModelJob.ImportRtForOperationAsync))]
    public async Task OperationVariants_HaveNoAutomaticRetry(string name)
    {
        var method = typeof(IImportModelJob).GetMethod(name)!;

        await Assert.That(method.GetCustomAttribute<AutomaticRetryAttribute>()!.Attempts).IsEqualTo(0);
    }

    [Test]
    public async Task ImportCk_ImportsTheKeysInOrderAndClearsThem()
    {
        CacheHolds("k-1", "k-2");

        await CreateJob().ImportCkForOperationAsync(Tenant, ["k-1", "k-2"], OperationId, null, null);

        await _importCk.Received(2).ImportAsync(Tenant, Arg.Any<string>(), Arg.Any<CancellationToken?>());
        await _cache.Received(1).DeleteCacheStreamAsync(Tenant, "k-1");
        await _cache.Received(1).DeleteCacheStreamAsync(Tenant, "k-2");
    }

    [Test]
    public async Task ImportCk_FailedImport_StillClearsEveryKey()
    {
        CacheHolds("k-1", "k-2");
        _importCk.ImportAsync(Tenant, Arg.Any<string>(), Arg.Any<CancellationToken?>())
            .ThrowsAsync(new InvalidOperationException("broken"));

        await Assert.That(async () =>
                await CreateJob().ImportCkForOperationAsync(Tenant, ["k-1", "k-2"], OperationId, null, null))
            .Throws<InvalidOperationException>();

        await _cache.Received(1).DeleteCacheStreamAsync(Tenant, "k-1");
        await _cache.Received(1).DeleteCacheStreamAsync(Tenant, "k-2");
    }

    [Test]
    public async Task ImportCk_SecondStart_ImportsNothing()
    {
        CacheHolds("k-1");
        var context = CkContext();
        context.SetJobParameter(OperationJobParameters.Started, true);

        await Assert.That(async () =>
                await CreateJob().ImportCkForOperationAsync(Tenant, ["k-1"], OperationId, context.Context, null))
            .Throws<JobFailedException>();

        await _importCk.DidNotReceiveWithAnyArgs().ImportAsync(default!, default!, default);
        await _cache.Received(1).DeleteCacheStreamAsync(Tenant, "k-1");
    }

    [Test]
    public async Task ImportCk_OperationNoLongerOpen_ImportsNothing()
    {
        CacheHolds("k-1");
        _gate.IsOperationOpenAsync(Tenant, OperationId, Arg.Any<CancellationToken>()).Returns(false);
        var context = CkContext();

        await Assert.That(async () =>
                await CreateJob().ImportCkForOperationAsync(Tenant, ["k-1"], OperationId, context.Context, null))
            .Throws<JobFailedException>();

        await Assert.That(context.GetJobParameter<string>(OperationJobParameters.Outcome))
            .IsEqualTo(DumpJobParameters.OperationClosedOutcome);
        await _importCk.DidNotReceiveWithAnyArgs().ImportAsync(default!, default!, default);
    }

    [Test]
    public async Task ImportRt_OperationNoLongerOpen_ImportsNothingAndClearsTheKey()
    {
        CacheHolds("k-rt");
        _gate.IsOperationOpenAsync(Tenant, OperationId, Arg.Any<CancellationToken>()).Returns(false);
        var context = new GenericFakePerformContext("job-1", Job.FromExpression<IImportModelJob>(j =>
            j.ImportRtForOperationAsync(Tenant, ImportStrategy.Insert, "k-rt", "user-1", RtPrincipalKind.Interactive,
                new List<string>(), null, OperationId, null, null)));

        await Assert.That(async () => await CreateJob().ImportRtForOperationAsync(Tenant, ImportStrategy.Insert, "k-rt",
                "user-1", RtPrincipalKind.Interactive, [], null, OperationId, context.Context, null))
            .Throws<JobFailedException>();

        await _importRt.DidNotReceiveWithAnyArgs()
            .ImportAsCallerAsync(default!, default!, default!, default, default!, default);
        await _cache.Received(1).DeleteCacheStreamAsync(Tenant, "k-rt");
    }

    private void CacheHolds(params string[] keys)
    {
        foreach (var key in keys)
        {
            _cache.GetCacheStreamByIdAsync(Tenant, key).Returns(_ => new CacheStream
            {
                Stream = new MemoryStream("{}"u8.ToArray()), ContentType = "application/json", FileName = key + ".json"
            });
        }
    }

    private static GenericFakePerformContext CkContext() =>
        new("job-1", Job.FromExpression<IImportModelJob>(j =>
            j.ImportCkForOperationAsync(Tenant, new List<string> { "k-1" }, OperationId, null, null)));

    private ImportModelJob CreateJob() =>
        new(Substitute.For<ILogger<ImportModelJob>>(), Substitute.For<ISystemContext>(), _cache,
            Substitute.For<ICompressionService>(), _importCk, _importRt, [TimeSpan.Zero], operationGate: _gate);
}
