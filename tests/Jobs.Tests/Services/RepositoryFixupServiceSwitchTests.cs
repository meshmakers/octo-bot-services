using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Bot.Generated.System.Bot.v3;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RepositoryUpdate.Services;

namespace Meshmakers.Octo.Backend.Jobs.Tests.Services;

/// <summary>
///     The fixup scripts switch at the only place that hands a fixup script to the MongoDB shell. It also covers a
///     fixup job that was queued before the switch was turned off, or by any other path than the route. Invariant: while
///     <c>Bot:FixupScripts:Enabled</c> is not exactly <c>true</c>, no fixup script runs and no fixup entity changes.
/// </summary>
public class RepositoryFixupServiceSwitchTests
{
    private const string TenantId = "fixuptenant";

    private sealed record Setup(RepositoryFixupService Service, IRepositoryOpsService Ops,
        ITenantRepository Repository, RtFixup Fixup);

    /// <summary>
    ///     A tenant with one enabled, not yet applied fixup - the shape a user with only a data role can create - and
    ///     the real switch over a configuration with the raw value <paramref name="enabled" /> (<c>null</c> = key
    ///     missing).
    /// </summary>
    private static Setup Create(string? enabled)
    {
        var fixup = new RtFixup
        {
            RtId = OctoObjectId.GenerateNewId(),
            Enabled = true,
            IsApplied = false,
            Order = 1,
            Script = "db.getSiblingDB('admin').getCollectionNames()"
        };
        var resultSet = Substitute.For<IResultSet<RtFixup>>();
        resultSet.TotalCount.Returns(1);
        resultSet.Items.Returns([fixup]);

        var repository = Substitute.For<ITenantRepository>();
        repository.GetSessionAsync().Returns(_ => Substitute.For<IOctoSession>());
        repository.GetRtEntitiesByTypeAsync<RtFixup>(Arg.Any<IOctoSession>(), Arg.Any<RtEntityQueryOptions>())
            .Returns(resultSet);

        var tenantContext = Substitute.For<ITenantContext>();
        tenantContext.GetTenantRepository().Returns(repository);
        tenantContext.DatabaseName.Returns(TenantId);

        var systemContext = Substitute.For<ISystemContext>();
        systemContext.FindTenantContextAsync(TenantId).Returns(tenantContext);

        var ops = Substitute.For<IRepositoryOpsService>();
        ops.ExecuteMongoShellScriptAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken?>())
            .Returns(new CommandResult { Success = true, Output = "ok" });

        var values = new Dictionary<string, string?>();
        if (enabled != null)
        {
            values[FixupScriptsSwitch.ConfigurationKey] = enabled;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var service = new RepositoryFixupService(NullLogger<RepositoryFixupService>.Instance, systemContext, ops,
            new FixupScriptsSwitch(configuration));
        return new Setup(service, ops, repository, fixup);
    }

    /// <summary>
    ///     Abuse case: a planted, enabled fixup and a fixup run (a queued job) with the switch off - no script runs and
    ///     the fixup stays as it was (not applied, no output).
    /// </summary>
    [Test]
    [Arguments("false")]
    [Arguments("")]
    [Arguments("1")]
    [Arguments("yes")]
    public async Task SwitchNotTrue_RunsNoScript_AndLeavesTheFixupUnchanged(string value)
    {
        var setup = Create(value);

        await setup.Service.FixupRepositoryAsync(TenantId);

        await AssertNothingRanAsync(setup);
    }

    /// <summary>Abuse case: the switch is missing from the configuration - treated as off (fail closed).</summary>
    [Test]
    public async Task SwitchMissing_RunsNoScript_AndLeavesTheFixupUnchanged()
    {
        var setup = Create(null);

        await setup.Service.FixupRepositoryAsync(TenantId);

        await AssertNothingRanAsync(setup);
    }

    /// <summary>Switched on, the run behaves as before: the script runs and the fixup is marked applied.</summary>
    [Test]
    public async Task SwitchOn_RunsTheScript_AndMarksTheFixupApplied()
    {
        var setup = Create("true");

        await setup.Service.FixupRepositoryAsync(TenantId);

        await setup.Ops.Received(1)
            .ExecuteMongoShellScriptAsync(TenantId, Arg.Any<string>(), Arg.Any<CancellationToken?>());
        await setup.Repository.Received(1)
            .UpdateOneRtEntityByIdAsync(Arg.Any<IOctoSession>(), setup.Fixup.RtId, setup.Fixup);
        await Assert.That(setup.Fixup.IsApplied).IsTrue();
        await Assert.That(setup.Fixup.Output).IsEqualTo("ok");
    }

    [Test]
    [Arguments("true", true)]
    [Arguments("TRUE", true)]
    [Arguments(" true ", true)]
    [Arguments(null, false)]
    [Arguments("", false)]
    [Arguments("false", false)]
    [Arguments("1", false)]
    [Arguments("yes", false)]
    [Arguments("on", false)]
    [Arguments("truee", false)]
    public async Task IsEnabledValue_IsTrueOnlyForExactlyTrue(string? value, bool expected)
    {
        await Assert.That(FixupScriptsSwitch.IsEnabledValue(value)).IsEqualTo(expected);
    }

    private static async Task AssertNothingRanAsync(Setup setup)
    {
        await setup.Ops.DidNotReceiveWithAnyArgs()
            .ExecuteMongoShellScriptAsync(default!, default!, default);
        await setup.Repository.DidNotReceiveWithAnyArgs()
            .UpdateOneRtEntityByIdAsync(default!, default, default(RtFixup)!);
        await Assert.That(setup.Fixup.IsApplied).IsFalse();
        await Assert.That(setup.Fixup.Output).IsNull();
        await Assert.That(setup.Fixup.AppliedAt).IsNull();
    }
}
