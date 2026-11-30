using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Hangfire.Storage;
using Meshmakers.Octo.Backend.BotServices.Consumers;
using Meshmakers.Octo.Backend.Jobs.Jobs;
using Meshmakers.Octo.Common.DistributionEventHub.Consumers;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands;
using NSubstitute;
using NSubstitute.Core;

namespace Meshmakers.Octo.Backend.Jobs.Tests.Consumers;

/// <summary>
///     AB#8705 — the consumer enqueues the RT import with the subject and the principal kind of the initiating caller,
///     so the job can hand both to the engine (types with a <c>writeAccess</c> block, AB#8574). A message of an older
///     producer carries no kind and is enqueued as <see cref="RtPrincipalKind.Unknown" />.
/// </summary>
public class ModelCommandsConsumerImportCallerTests
{
    private readonly IBackgroundJobClient _jobs = Substitute.For<IBackgroundJobClient>();

    public ModelCommandsConsumerImportCallerTests()
    {
        _jobs.Create(Arg.Any<Job>(), Arg.Any<IState>()).Returns("job-1");
    }

    private static IDistributedContext<T> Context<T>(T message) where T : class
    {
        var context = Substitute.For<IDistributedContext<T>>();
        context.Message.Returns(message);
        return context;
    }

    private Job EnqueuedJob()
    {
        return (Job)_jobs.ReceivedCalls().Single(c => c.GetMethodInfo().Name == nameof(IBackgroundJobClient.Create))
            .GetArguments()[0]!;
    }

    [Test]
    [Arguments(RtPrincipalKind.Interactive)]
    [Arguments(RtPrincipalKind.Client)]
    public async Task ImportRt_EnqueuesTheJobWithSubjectAndPrincipalKind(RtPrincipalKind kind)
    {
        var consumer = new ModelCommandsConsumer(_jobs);
        var context = Context(new ImportRtCommandRequest("tenant-1", ImportStrategy.Upsert, "cache-key")
        {
            InitiatedBySubjectId = "user-1",
            InitiatedByPrincipalKind = kind
        });

        await consumer.ConsumeAsync(context);

        var job = EnqueuedJob();
        await Assert.That(job.Method.Name).IsEqualTo(nameof(IImportModelJob.ImportRtAsync));
        await Assert.That(job.Method.GetParameters().Any(p => p.ParameterType == typeof(RtPrincipalKind))).IsTrue();
        await Assert.That(job.Args.Contains("user-1")).IsTrue();
        await Assert.That(job.Args.OfType<RtPrincipalKind>().Single()).IsEqualTo(kind);
        await context.Received(1).RespondAsync(Arg.Is<JobCreatedResponse>(r => r.JobId == "job-1"));
    }

    [Test]
    public async Task ImportRt_EnqueuesTheJobWithTheCallersRoles()
    {
        // AB#10108: the roles reach the job, which hands them to the engine (data-permission write rules).
        var consumer = new ModelCommandsConsumer(_jobs);
        var context = Context(new ImportRtCommandRequest("tenant-1", ImportStrategy.Upsert, "cache-key")
        {
            InitiatedBySubjectId = "user-1",
            InitiatedByPrincipalKind = RtPrincipalKind.Interactive,
            InitiatedByRoleNames = ["NoteOwner", "Analyst"]
        });

        await consumer.ConsumeAsync(context);

        var job = EnqueuedJob();
        await Assert.That(job.Method.GetParameters().Any(p => p.ParameterType == typeof(IReadOnlyList<string>)))
            .IsTrue();
        var roles = job.Args.OfType<IReadOnlyList<string>>().Single();
        await Assert.That(roles.SequenceEqual(["NoteOwner", "Analyst"])).IsTrue();
    }

    [Test]
    public async Task ImportRt_MessageWithoutRoles_IsEnqueuedWithNullRoles()
    {
        // An older producer: null roles, which the engine judges as a caller without roles (fail closed).
        var consumer = new ModelCommandsConsumer(_jobs);
        var context = Context(new ImportRtCommandRequest("tenant-1", ImportStrategy.Upsert, "cache-key")
        {
            InitiatedBySubjectId = "user-1"
        });

        await consumer.ConsumeAsync(context);

        var job = EnqueuedJob();
        var rolesIndex = Array.FindIndex(job.Method.GetParameters(),
            p => p.ParameterType == typeof(IReadOnlyList<string>));
        await Assert.That(rolesIndex).IsGreaterThanOrEqualTo(0);
        await Assert.That(job.Args[rolesIndex]).IsNull();
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    public async Task ImportRt_Roles_SurviveTheHangfireInvocationRoundTrip(int shape)
    {
        // null stays null (fail closed in the engine), an empty list stays empty, a list stays the same list.
        IReadOnlyList<string>? roles = shape switch { 0 => null, 1 => [], _ => ["NoteOwner", "Analyst"] };
        var consumer = new ModelCommandsConsumer(_jobs);
        await consumer.ConsumeAsync(Context(new ImportRtCommandRequest("tenant-1", ImportStrategy.Upsert, "cache-key")
        {
            InitiatedBySubjectId = "user-1", InitiatedByRoleNames = roles
        }));

        var back = InvocationData.SerializeJob(EnqueuedJob()).DeserializeJob();

        var rolesIndex = Array.FindIndex(back.Method.GetParameters(),
            p => p.ParameterType == typeof(IReadOnlyList<string>));
        await Assert.That(rolesIndex).IsGreaterThanOrEqualTo(0);
        var backRoles = (IReadOnlyList<string>?)back.Args[rolesIndex];
        if (roles == null)
        {
            await Assert.That(backRoles).IsNull();
        }
        else
        {
            await Assert.That(backRoles).IsNotNull();
            await Assert.That(backRoles!.SequenceEqual(roles)).IsTrue();
        }
    }

    [Test]
    public async Task ImportRt_AJobStoredWithTheSignatureWithoutRoles_ResolvesToTheOlderOverload()
    {
        // A job enqueued before the roles were passed keeps its stored signature (subject, kind, token).
        var job = Job.FromExpression<IImportModelJob>(j =>
            j.ImportRtAsync("tenant-1", ImportStrategy.Upsert, "cache-key", "user-1", RtPrincipalKind.Interactive,
                null));

        var back = InvocationData.SerializeJob(job).DeserializeJob();

        await Assert.That(back.Method.GetParameters().Length).IsEqualTo(6);
        await Assert.That(back.Method.GetParameters().Any(p => p.ParameterType == typeof(IReadOnlyList<string>)))
            .IsFalse();
    }

    [Test]
    public async Task ImportRt_MessageOfAnOlderProducer_IsEnqueuedAsUnknown()
    {
        var consumer = new ModelCommandsConsumer(_jobs);
        var context = Context(new ImportRtCommandRequest("tenant-1", ImportStrategy.Insert, "cache-key")
        {
            InitiatedBySubjectId = "user-1"
        });

        await consumer.ConsumeAsync(context);

        await Assert.That(EnqueuedJob().Args.OfType<RtPrincipalKind>().Single()).IsEqualTo(RtPrincipalKind.Unknown);
    }
}
