using System.Text;
using System.Text.Json;
using Meshmakers.Octo.Backend.BotServices.Methods;
using Meshmakers.Octo.Backend.Jobs.IndexUpgrade;
using Meshmakers.Octo.Backend.Jobs.Tests.IndexUpgrade;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.ModelCatalogs;
using Meshmakers.Octo.ConstructionKit.Models.System.Bot.Generated.System.Bot.v3;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Methods;
using Meshmakers.Octo.Services.Infrastructure.Configuration;
using Meshmakers.Octo.Services.Infrastructure.Services;
using Meshmakers.Octo.Services.Methods;
using Meshmakers.Octo.Services.Methods.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Meshmakers.Octo.Backend.Jobs.Tests.Methods;

/// <summary>
///     The handlers of <c>TenantRepository.GetIndexUpgradeState-1</c> and <c>StartIndexUpgrade-1</c>, and who may call
///     them: the validator and the evaluator the method host uses judge a token against the declaration of the embedded
///     model.
/// </summary>
public class TenantRepositoryIndexUpgradeHandlerTests
{
    private const string SystemTenant = "octosystem";
    private const string Parent = "parent";
    private const string Child = "child";
    private const string Sibling = "sibling";
    private const string Grandchild = "grandchild";
    private const string Role = "TenantManagement";

    private readonly IIndexUpgradeScheduler _scheduler = Substitute.For<IIndexUpgradeScheduler>();
    private readonly IIndexUpgradeStateReader _stateReader = Substitute.For<IIndexUpgradeStateReader>();
    private readonly ISystemContext _systemContext = Substitute.For<ISystemContext>();
    private readonly ITenantHierarchyReader _hierarchy = Hierarchy();
    private readonly ListLogger<IndexUpgradeTargetGuard> _guardLog = new();

    public TenantRepositoryIndexUpgradeHandlerTests()
    {
        _systemContext.TenantId.Returns(SystemTenant);
        _stateReader.ExistsAsync(Arg.Any<string>()).Returns(true);
        _stateReader.ReadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new IndexUpgradeTenantState([], true, null, null));
        _scheduler.Start(Arg.Any<string>(), Arg.Any<bool>())
            .Returns(new IndexUpgradeStart(IndexUpgradeStartOutcome.Started, "job-1", true));
    }

    [Test]
    [Arguments("own tenant, no target", Child, null, Child)]
    [Arguments("own tenant, blank target", Child, "  ", Child)]
    [Arguments("own tenant named", Child, Child, Child)]
    [Arguments("own tenant, other spelling", Child, " CHILD ", Child)]
    [Arguments("parent on its direct child", Parent, Child, Child)]
    [Arguments("parent on its direct child, other spelling", Parent, " ChilD\t", Child)]
    [Arguments("system tenant on a child", SystemTenant, Child, Child)]
    [Arguments("system tenant on a grandchild", SystemTenant, Grandchild, Grandchild)]
    [Arguments("system tenant on itself", SystemTenant, SystemTenant, SystemTenant)]
    [Arguments("parent on its grandchild", Parent, Grandchild, null)]
    [Arguments("sibling", Sibling, Child, null)]
    [Arguments("sibling, other spelling", Sibling, " CHILD", null)]
    [Arguments("child on its parent", Child, Parent, null)]
    [Arguments("child on the system tenant", Child, SystemTenant, null)]
    [Arguments("child on the system tenant, other spelling", Child, "OctoSystem ", null)]
    [Arguments("unknown tenant", Parent, "unknown", null)]
    [Arguments("unknown tenant of a system user", SystemTenant, "unknown", null)]
    public async Task BothMethods_ReachExactlyTheAllowedTargets_AndActOnlyOnTheCheckedTenant(string name,
        string tokenTenant, string? target, string? actsOn)
    {
        var start = await StartAsync(User(tokenTenant), tokenTenant, target);
        var state = await ReadStateAsync(User(tokenTenant), tokenTenant, target);

        await Assert.That(start.IsSuccess).IsEqualTo(actsOn != null).Because(name);
        await Assert.That(state.IsSuccess).IsEqualTo(actsOn != null).Because(name);
        // Every read, existence check and start names exactly the tenant the guard allowed; nothing at all when refused.
        var tenants = _stateReader.ReceivedCalls().Concat(_scheduler.ReceivedCalls())
            .Select(c => (string)c.GetArguments()[0]!).Distinct().ToArray();
        await Assert.That(tenants).IsEquivalentTo(actsOn == null ? [] : new[] { actsOn }).Because(name);
    }

    [Test]
    [Arguments("StartIndexUpgrade-1")]
    [Arguments("GetIndexUpgradeState-1")]
    public async Task RefusedTargets_GetTheIdenticalAnswer_ThatOfAMissingRole(string method)
    {
        var start = method == "StartIndexUpgrade-1";
        var answers = new HashSet<string>();
        foreach (var (home, target) in new[]
                 {
                     (Sibling, Child), (Parent, Grandchild), (Child, Parent), (Child, SystemTenant), (Child, "unknown"),
                     (SystemTenant, "unknown")
                 })
        {
            var failure = start
                ? (await StartAsync(User(home), home, target)).Failure!
                : (await ReadStateAsync(User(home), home, target)).Failure!;
            answers.Add(failure.Code + "|" + string.Join(",", failure.Parameters.OrderBy(p => p.Key)));
        }

        await Assert.That(answers.Count).IsEqualTo(1);
        var missingRole = CkMethodAuthorizationErrors.Forbidden(start
            ? SystemBotCkIds.TenantRepositoryStartIndexUpgradeMethodId
            : SystemBotCkIds.TenantRepositoryGetIndexUpgradeStateMethodId);
        await Assert.That(answers.Single())
            .IsEqualTo(missingRole.Code + "|" + string.Join(",", missingRole.Parameters.OrderBy(p => p.Key)));
    }

    [Test]
    [Arguments(Child, Child, true)]
    [Arguments(Parent, Child, false)]
    [Arguments(SystemTenant, Child, false)]
    public async Task TheMethodHost_RefusesACallOnTheRouteOfAnotherTenant_AndEveryCallWithoutTheRole(string tokenTenant,
        string callTenant, bool allowed)
    {
        foreach (var method in new[] { "GetIndexUpgradeState-1", "StartIndexUpgrade-1" })
        {
            await Assert.That((await AuthorizeAsync(method, tokenTenant, callTenant, Role)).Allowed).IsEqualTo(allowed);
            await Assert.That((await AuthorizeAsync(method, tokenTenant, tokenTenant, "UserManagement")).Allowed)
                .IsFalse();
        }
    }

    [Test]
    [Arguments(SystemTenant)]
    [Arguments(Parent)]
    public async Task ServiceToken_NeverReachesAnotherTenant(string home)
    {
        // Also the client that may call every tenant: the method host admits its token on any route.
        var service = new CkMethodPrincipal(null, [Role], ["octo_api"], "client-1", home)
            { IsFromAccessToken = true, TokenTenantId = home, TokenClientId = "client-1" };

        await Assert.That((await StartAsync(service, home, Child)).Failure!.Code)
            .IsEqualTo(CkMethodErrorCodes.MethodForbidden);
        await Assert.That((await ReadStateAsync(service, Sibling, Child)).Failure!.Code)
            .IsEqualTo(CkMethodErrorCodes.MethodForbidden);
        await Assert.That(_stateReader.ReceivedCalls()).IsEmpty();
        await Assert.That(_scheduler.ReceivedCalls()).IsEmpty();
        await Assert.That(_hierarchy.ReceivedCalls()).IsEmpty();
    }

    [Test]
    [Arguments(SystemTenant)]
    [Arguments(Parent)]
    public async Task DelegatedToken_NeverReachesAnotherTenant_WithTheAnswerOfAServiceToken(string home)
    {
        var delegated = User(home) with { IsDelegated = true };
        var service = new CkMethodPrincipal(null, [Role], ["octo_api"], "client-1", home)
            { IsFromAccessToken = true, TokenTenantId = home, TokenClientId = "client-1" };

        var start = (await StartAsync(delegated, home, Child)).Failure!;
        var state = (await ReadStateAsync(delegated, home, Child)).Failure!;

        await Assert.That(Text(start)).IsEqualTo(Text((await StartAsync(service, home, Child)).Failure!));
        await Assert.That(Text(state)).IsEqualTo(Text((await ReadStateAsync(service, home, Child)).Failure!));
        await Assert.That(start.Code).IsEqualTo(CkMethodErrorCodes.MethodForbidden);
        await Assert.That(state.Code).IsEqualTo(CkMethodErrorCodes.MethodForbidden);
        await Assert.That(_stateReader.ReceivedCalls()).IsEmpty();
        await Assert.That(_scheduler.ReceivedCalls()).IsEmpty();
        await Assert.That(_hierarchy.ReceivedCalls()).IsEmpty();

        static string Text(CkMethodFailure failure) =>
            failure.Code + "|" + string.Join(",", failure.Parameters.OrderBy(p => p.Key));
    }

    [Test]
    [Arguments(SystemTenant)]
    [Arguments(Child)]
    public async Task DelegatedToken_InItsOwnTenant_IsAnOrdinaryAdministrator(string home)
    {
        // Allowed as for every tenant administrator, but never with the rank that builds outside the window.
        var delegated = User(home) with { IsDelegated = true };

        await Assert.That((await StartAsync(delegated, home, null)).IsSuccess).IsTrue();
        await Assert.That((await ReadStateAsync(delegated, home, home)).IsSuccess).IsTrue();

        _scheduler.Received(1).Start(home, false);
        _scheduler.DidNotReceive().Start(Arg.Any<string>(), true);
    }

    [Test]
    [Arguments(null, null, true)]
    [Arguments("act", "pipeline-service", false)]
    [Arguments("amr", "delegation", false)]
    [Arguments("amr", "impersonation", false)]
    public async Task SystemTenantToken_AsTheMethodHostReadsIt_IsASystemAdministratorOnlyWhenNotDelegated(
        string? claim, string? value, bool systemAdministrator)
    {
        var caller = await AuthorizeAsync("StartIndexUpgrade-1", SystemTenant, SystemTenant, Role, claim, value);
        await Assert.That(caller.Allowed).IsTrue();

        await StartAsync(caller.Principal, SystemTenant, null);
        var foreign = await StartAsync(caller.Principal, SystemTenant, Grandchild);

        _scheduler.Received(1).Start(SystemTenant, systemAdministrator);
        await Assert.That(foreign.IsSuccess).IsEqualTo(systemAdministrator);
    }

    [Test]
    public async Task RealHierarchyReader_MovedTenant_IsReachedUntilTheCacheExpires_AndARegistryErrorRefuses()
    {
        var isChild = true;
        var parent = Substitute.For<ITenantContext>();
        parent.GetAdminSessionAsync().Returns(_ => Substitute.For<IOctoAdminSession>());
        parent.IsChildTenantExistingAsync(Arg.Any<IOctoAdminSession>(), Child).Returns(_ => isChild);
        _systemContext.TryFindTenantContextAsync(Parent).Returns(parent);
        var cached = Reader(TimeSpan.FromHours(1));
        var expiring = Reader(TimeSpan.FromMilliseconds(1));

        await Assert.That(await AllowedAsync(cached)).IsTrue();
        await Assert.That(await AllowedAsync(expiring)).IsTrue();

        isChild = false; // moved to another parent
        await Task.Delay(50);
        await Assert.That(await AllowedAsync(cached)).IsTrue(); // the documented delay
        await Assert.That(await AllowedAsync(expiring)).IsFalse();

        isChild = true;
        await Assert.That(await AllowedAsync(Reader(TimeSpan.Zero))).IsTrue();
        parent.IsChildTenantExistingAsync(Arg.Any<IOctoAdminSession>(), Child)
            .Returns<bool>(_ => throw new InvalidOperationException("registry not readable"));
        await Assert.That(await AllowedAsync(Reader(TimeSpan.Zero))).IsFalse();

        TenantHierarchyReader Reader(TimeSpan cacheDuration) => new(_systemContext,
            Options.Create(new TenantAuthorizationOptions { TenantHierarchyCacheDuration = cacheDuration }),
            NullLogger<TenantHierarchyReader>.Instance);

        async Task<bool> AllowedAsync(ITenantHierarchyReader reader) =>
            (await new IndexUpgradeTargetGuard(reader, _guardLog).ResolveAsync(
                Request(SystemBotCkIds.TenantRepositoryStartIndexUpgradeMethodId, null, Parent), User(Parent), Child,
                true)).TenantId == Child;
    }

    [Test]
    public async Task CallerWithoutATokenOfTheCallTenant_ReachesNoOtherTenant()
    {
        foreach (var principal in new[] { null, User(SystemTenant), User(null) })
        {
            // The call runs in Parent, but the token is of another tenant, of none, or missing.
            await Assert.That((await StartAsync(principal, Parent, Child)).Failure!.Code)
                .IsEqualTo(CkMethodErrorCodes.MethodForbidden);
        }

        await Assert.That(_scheduler.ReceivedCalls()).IsEmpty();
    }

    [Test]
    public async Task UnreadableHierarchy_Refuses()
    {
        _hierarchy.IsChildTenantAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns<bool>(_ => throw new InvalidOperationException("no database"));

        var start = await StartAsync(User(SystemTenant), SystemTenant, Child);
        var state = await ReadStateAsync(User(Parent), Parent, Child);

        await Assert.That(start.Failure!.Code).IsEqualTo(CkMethodErrorCodes.MethodForbidden);
        await Assert.That(state.Failure!.Code).IsEqualTo(CkMethodErrorCodes.MethodForbidden);
        await Assert.That(_stateReader.ReceivedCalls()).IsEmpty();
        await Assert.That(_scheduler.ReceivedCalls()).IsEmpty();
    }

    [Test]
    public async Task ForeignTarget_IsLoggedWithTheClientAndBothTenants_OwnTargetIsNot()
    {
        await StartAsync(User(Child), Child, null);
        await Assert.That(_guardLog.Entries).IsEmpty();

        await StartAsync(User(Parent), Parent, Child);
        await ReadStateAsync(User(Parent), Parent, Child);
        await StartAsync(User(Child), Child, "x' granted,\n\u2028target tenant 'y" + new string('x', 500));

        var log = _guardLog.Entries.ToArray();
        await Assert.That(log.Select(e => e.Level).ToArray())
            .IsEquivalentTo(new[] { LogLevel.Warning, LogLevel.Information, LogLevel.Warning });
        await Assert.That(log[0].Message).IsEqualTo(
            $"IndexUpgrade cross-tenant call: granted, method '{SystemBotCkIds.TenantRepositoryStartIndexUpgradeMethodId}', " +
            "client 'studio' of tenant 'parent', target tenant 'child'");
        await Assert.That(log[2].Message).Contains("refused");
        // The target cannot end its field: no quote, blank or line separator of the caller reaches the line.
        await Assert.That(log[2].Message).Contains("target tenant 'x__granted___target_tenant__yxxx");
        await Assert.That(log[2].Message.Length).IsLessThan(400);
        await Assert.That(log.Any(e => e.Message.Contains("user-1", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    [Arguments("system user", SystemTenant, "user-1", null, Role, true)]
    [Arguments("system user, other casing", "OctoSystem", "user-1", null, Role, true)]
    [Arguments("system user without the role", SystemTenant, "user-1", null, "UserManagement", false)]
    [Arguments("client credentials of the system tenant", SystemTenant, null, "client-1", Role, false)]
    [Arguments("parent user", Parent, "user-1", null, Role, false)]
    [Arguments("own user", Child, "user-1", null, Role, false)]
    [Arguments("token without a tenant", null, "user-1", null, Role, false)]
    public async Task Start_OnlyAUserOfTheSystemTenantIsASystemAdministrator(string name, string? tokenTenant,
        string? subject, string? clientId, string role, bool expected)
    {
        // TenantId of the principal is the tenant of the call; here it even names the system tenant and must not count.
        var principal = new CkMethodPrincipal(subject, [role], ["octo_api"], clientId, SystemTenant)
            { IsFromAccessToken = true, TokenTenantId = tokenTenant };

        await StartHandler().HandleAsync(StartContext(principal), CancellationToken.None);

        _scheduler.Received(1).Start(Child, expected);
        await Assert.That(name).IsNotEmpty();
    }

    [Test]
    public async Task Start_ForgedInformationalCaller_DoesNotCount()
    {
        var principal = new CkMethodPrincipal("user-1", [Role], ["octo_api"], null, Child)
            { IsFromAccessToken = true, TokenTenantId = Child };
        var forged = new CkMethodCaller { SubjectId = "root", TenantId = SystemTenant, Roles = [Role] };

        await StartHandler().HandleAsync(StartContext(principal, forged), CancellationToken.None);
        await StartHandler().HandleAsync(StartContext(null, forged), CancellationToken.None);

        _scheduler.Received(2).Start(Child, false);
        _scheduler.DidNotReceive().Start(Arg.Any<string>(), true);
        await Assert.That(_scheduler.ReceivedCalls().Count()).IsEqualTo(2);
    }

    [Test]
    [Arguments(SystemTenant, true)]
    [Arguments(Parent, false)]
    public async Task Start_OfAForeignTarget_KeepsTheRankOfTheHomeTenant(string home, bool systemAdministrator)
    {
        await StartAsync(User(home), home, Child);

        _scheduler.Received(1).Start(Child, systemAdministrator);
        await Assert.That(_scheduler.ReceivedCalls().Count()).IsEqualTo(1);
    }

    [Test]
    [Arguments(IndexUpgradeStartOutcome.SwitchedOff, "INDEX_UPGRADE_SWITCHED_OFF", null)]
    [Arguments(IndexUpgradeStartOutcome.WindowClosed, "INDEX_UPGRADE_WINDOW_CLOSED", "window-closed")]
    [Arguments(IndexUpgradeStartOutcome.WindowSwitchedOff, "INDEX_UPGRADE_WINDOW_CLOSED", "window-switched-off")]
    public async Task Start_Refusal_IsADeclaredError(IndexUpgradeStartOutcome refusal, string code, string? reason)
    {
        _scheduler.Start(Child, Arg.Any<bool>()).Returns(new IndexUpgradeStart(refusal));

        var outcome = await StartHandler().HandleAsync(StartContext(User(Child)), CancellationToken.None);

        await Assert.That(outcome.Failure!.Code).IsEqualTo(code);
        await Assert.That(outcome.Failure.Parameters.GetValueOrDefault("reason")).IsEqualTo(reason);
        await Assert.That((await MethodAsync("StartIndexUpgrade-1")).Errors!.Select(e => e.Code)).Contains(code);
    }

    [Test]
    public async Task Start_ReturnsTheJob_AndWhetherItIsNew()
    {
        var created = await StartHandler().HandleAsync(StartContext(User(Child)), CancellationToken.None);
        _scheduler.Start(Child, Arg.Any<bool>())
            .Returns(new IndexUpgradeStart(IndexUpgradeStartOutcome.Started, "job-1"));
        var existing = await StartHandler().HandleAsync(StartContext(User(Child)), CancellationToken.None);

        await Assert.That(JsonSerializer.Serialize(created.Value!.Value, CkMethodJson.Options))
            .IsEqualTo("{\"jobId\":\"job-1\",\"isNew\":true}");
        await Assert.That(existing.Value!.Value!.IsNew).IsFalse();
    }

    [Test]
    public async Task UnknownTenant_IsTargetNotFound_AndStartsNothing()
    {
        _stateReader.ExistsAsync(Child).Returns(false);
        _stateReader.ReadAsync(Child, Arg.Any<CancellationToken>()).Returns((IndexUpgradeTenantState?)null);

        var start = await StartHandler().HandleAsync(StartContext(User(Child)), CancellationToken.None);
        var state = await ReadStateAsync();

        await Assert.That(start.Failure!.Code).IsEqualTo(CkMethodErrorCodes.MethodTargetNotFound);
        await Assert.That(state.Failure!.Code).IsEqualTo(CkMethodErrorCodes.MethodTargetNotFound);
        await Assert.That(_scheduler.ReceivedCalls()).IsEmpty();
    }

    [Test]
    public async Task State_CarriesEverything_AndSurvivesTheWire()
    {
        var started = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        _stateReader.ReadAsync(Child, Arg.Any<CancellationToken>()).Returns(new IndexUpgradeTenantState(
            [
                new IndexUpgradeCollectionState("RtEntity_A", 0, 3, null, null),
                new IndexUpgradeCollectionState("RtEntity_B", 2, 1, LegacyIndexCategory.ModelNotAvailable, "Old-1.0.0")
            ], true,
            new IndexUpgradeRunRecord
            {
                TenantId = Child, JobId = "job-0", Trigger = "manual", Status = IndexUpgradeRunStatus.Failed,
                StartedAt = started, EndedAt = started.AddSeconds(2), DurationMs = 2000, Error = new string('x', 5000),
                Warning = "w"
            }, new IndexUpgradeActiveJob("job-1", false)));

        var outcome = await ReadStateAsync();
        var json = JsonSerializer.Serialize(outcome.Value!.Value, CkMethodJson.Options);
        var read = JsonSerializer.Deserialize<RtIndexUpgradeStateResultRecord>(json, CkMethodJson.Options)!;

        await Assert.That(read.IsUpgraded).IsFalse();
        await Assert.That(read.LegacyIndexCount).IsEqualTo(2);
        await Assert.That(read.JobId).IsEqualTo("job-1");
        await Assert.That(read.JobState).IsEqualTo("Pending");
        await Assert.That(read.Collections.Select(c =>
                $"{c.CollectionName}|{c.IsUpgraded}|{c.LegacyIndexCount}|{c.UpgradedIndexCount}|{c.LegacyCategory}|{c.ModelId}")
            .ToArray()).IsEquivalentTo(new[]
        {
            "RtEntity_A|True|0|3||", "RtEntity_B|False|2|1|ModelNotAvailable|Old-1.0.0"
        });
        var run = read.LastRun!;
        await Assert.That($"{run.Status}|{run.Trigger}|{run.JobId}|{run.DurationMs}|{run.Warning}")
            .IsEqualTo("Failed|manual|job-0|2000|w");
        await Assert.That(run.StartedAt).IsEqualTo(started);
        await Assert.That(run.EndedAt).IsEqualTo(started.AddSeconds(2));
        await Assert.That(run.Error!.Length).IsEqualTo(2000);
    }

    [Test]
    public async Task State_NothingRunSoFar_LeavesLastRunAndJobEmpty_AndUnreadableMetadataIsUnknown()
    {
        _stateReader.ReadAsync(Child, Arg.Any<CancellationToken>()).Returns(new IndexUpgradeTenantState(
            [new IndexUpgradeCollectionState("RtEntity_A", 1, 0, null, null)], false, null, null));

        var record = (await ReadStateAsync()).Value!.Value!;

        await Assert.That(record.LastRun).IsNull();
        await Assert.That(record.JobId).IsNull();
        await Assert.That(record.JobState).IsNull();
        await Assert.That(record.Collections.Single().LegacyCategory).IsEqualTo("Unknown");
    }

    private Task<CkMethodOutcome<TenantRepositoryGetIndexUpgradeStateResult>> ReadStateAsync() =>
        ReadStateAsync(User(Child), Child, null);

    private Task<CkMethodOutcome<TenantRepositoryGetIndexUpgradeStateResult>> ReadStateAsync(
        CkMethodPrincipal? principal, string callTenant, string? target) =>
        new TenantRepositoryGetIndexUpgradeStateHandler(_stateReader, Guard()).HandleAsync(
            new CkMethodContext<TenantRepositoryGetIndexUpgradeStateParameters>(
                Request(SystemBotCkIds.TenantRepositoryGetIndexUpgradeStateMethodId, null, callTenant),
                new TenantRepositoryGetIndexUpgradeStateParameters { TargetTenantId = target })
                { CallerPrincipal = principal },
            CancellationToken.None);

    private Task<CkMethodOutcome<TenantRepositoryStartIndexUpgradeResult>> StartAsync(CkMethodPrincipal? principal,
        string callTenant, string? target) =>
        StartHandler().HandleAsync(
            new CkMethodContext<TenantRepositoryStartIndexUpgradeParameters>(
                Request(SystemBotCkIds.TenantRepositoryStartIndexUpgradeMethodId, null, callTenant),
                new TenantRepositoryStartIndexUpgradeParameters { TargetTenantId = target })
                { CallerPrincipal = principal },
            CancellationToken.None);

    private IndexUpgradeTargetGuard Guard() => new(_hierarchy, _guardLog);

    private TenantRepositoryStartIndexUpgradeHandler StartHandler() => new(_scheduler, _stateReader, Guard(), _systemContext,
        NullLogger<TenantRepositoryStartIndexUpgradeHandler>.Instance);

    private static CkMethodPrincipal User(string? tokenTenant) =>
        new("user-1", [Role], ["octo_api"], null, Child)
            { IsFromAccessToken = true, TokenTenantId = tokenTenant, TokenClientId = "studio" };

    private static CkMethodContext<TenantRepositoryStartIndexUpgradeParameters> StartContext(
        CkMethodPrincipal? principal, CkMethodCaller? caller = null) =>
        new(Request(SystemBotCkIds.TenantRepositoryStartIndexUpgradeMethodId, caller),
            new TenantRepositoryStartIndexUpgradeParameters()) { CallerPrincipal = principal };

    private static CkMethodRequest Request(string methodId, CkMethodCaller? caller,
        string callTenant = Child) => new(callTenant)
    {
        InvocationId = Guid.NewGuid(), MethodId = methodId, CkTypeId = "System.Bot/TenantRepository",
        DeadlineUtc = DateTime.UtcNow.AddSeconds(15), Caller = caller
    };

    private static async Task<CkMethodDto> MethodAsync(string methodId)
    {
        await using var provider = new ServiceCollection().AddLogging().Also(s => s.AddRuntimeEngine())
            .Also(s => s.AddCkModelSystemBotV3()).BuildServiceProvider();
        var root = await provider.GetServices<ICkEmbeddedModel>().Single(m => m.ModelId.Name == "System.Bot")
            .GetCompiledModelRootAsync(new OperationResult());
        return root.Types!.Single(t => t.TypeId.Name == "TenantRepository").Methods!.Single(m => m.MethodId == methodId);
    }

    /// <summary>The caller token validator and the role evaluator of the method host, on the embedded declaration.</summary>
    private static async Task<(bool Allowed, CkMethodPrincipal? Principal, CkMethodFailure? Failure)> AuthorizeAsync(
        string method, string tokenTenant, string callTenant, string role, string? claim = null, string? value = null)
    {
        var declaration = await MethodAsync(method);
        var qualified = method == "StartIndexUpgrade-1"
            ? SystemBotCkIds.TenantRepositoryStartIndexUpgradeMethodId
            : SystemBotCkIds.TenantRepositoryGetIndexUpgradeStateMethodId;
        var definitions = Substitute.For<ICkMethodAuthorizationDefinitionSource>();
        definitions.Find(callTenant, Arg.Any<string>(), Arg.Any<string>()).Returns(declaration);
        var services = new ServiceCollection();
        services.AddLogging();
        var environment = Substitute.For<IHostEnvironment>();
        environment.EnvironmentName.Returns(Environments.Development);
        services.AddSingleton(environment);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(definitions);
        services.AddSingleton(Hierarchy());
        services.AddCkMethodCallerTokenValidation();
        services.Configure<CkMethodTokenOptions>(o =>
        {
            o.Authority = "https://localhost/";
            o.DisableValidation = true; // signature and issuer are not the subject here; tenant and role rules apply
        });
        await using var provider = services.BuildServiceProvider();

        var result = await provider.GetRequiredService<ICkMethodCallerTokenValidator>()
            .ValidateForRequestAsync(Token(tokenTenant, role, claim, value), callTenant, qualified, "System.Bot/TenantRepository");
        if (!result.IsValid)
        {
            return (false, null, result.Failure);
        }

        var decision = new CkMethodAuthorizationEvaluator(Options.Create(new CkMethodAuthorizationOptions())).Evaluate(
            declaration.Authorization, declaration.Kind, null, result.Principal,
            new CkMethodCallContext(callTenant, qualified));
        return (decision.Allowed, result.Principal, null);
    }

    /// <summary>The registry: one level for an ordinary parent, every registered tenant for the system tenant.</summary>
    private static ITenantHierarchyReader Hierarchy()
    {
        var hierarchy = Substitute.For<ITenantHierarchyReader>();
        hierarchy.IsChildTenantAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(call =>
            (call.ArgAt<string>(0), call.ArgAt<string>(1)) switch
            {
                (SystemTenant, Parent or Child or Sibling or Grandchild) => true,
                (Parent, Child) or (Parent, Sibling) or (Child, Grandchild) => true,
                _ => false
            });
        return hierarchy;
    }

    /// <summary>An unsigned JWT of a user, with one more claim when <paramref name="claim" /> is set.</summary>
    private static string Token(string tenantId, string role, string? claim, string? value)
    {
        var payload = new Dictionary<string, string>
        {
            ["sub"] = "user-1", ["client_id"] = "studio", ["tenant_id"] = tenantId, ["role"] = role,
            ["scope"] = "octo_api"
        };
        if (claim != null)
        {
            payload[claim] = value!;
        }

        static string Encode(object value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

        return Encode(new { alg = "none", typ = "JWT" }) + "." +
               Encode(payload) + ".";
    }
}

file static class ServiceCollectionTestExtensions
{
    public static IServiceCollection Also(this IServiceCollection services, Action<IServiceCollection> add)
    {
        add(services);
        return services;
    }
}
