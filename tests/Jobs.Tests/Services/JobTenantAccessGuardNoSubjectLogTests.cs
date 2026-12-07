using System.Security.Claims;
using Meshmakers.Octo.Backend.BotServices.Services;
using Meshmakers.Octo.Services.Infrastructure.Configuration;
using Meshmakers.Octo.Services.Infrastructure.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Backend.Jobs.Tests.Services;

/// <summary>
///     AB#10636: no log line of the job tenant access guard names the caller's subject (<c>sub</c>), for a user token
///     and for a client-credentials token. One test per decision that logs; each line names the client instead
///     (<c>RtLoggableCaller</c>: exactly the <c>client_id</c> claim, sanitized, <c>none</c> when missing).
/// </summary>
public class JobTenantAccessGuardNoSubjectLogTests
{
    private const string Subject = "6600000000000000000000ff";
    private const string JobTenant = "meshtest";
    private const string ForeignTenant = "othertenant";
    private const string ParentTenant = "parenttenant";

    private static ClaimsPrincipal UserToken(string? tenantId, string? clientId, string subject = Subject)
    {
        var claims = new List<Claim> { new("sub", subject) };
        if (tenantId != null)
        {
            claims.Add(new Claim("tenant_id", tenantId));
        }

        if (clientId != null)
        {
            claims.Add(new Claim("client_id", clientId));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"));
    }

    private static ClaimsPrincipal ServiceToken(string clientId, string? tenantId)
    {
        var claims = new List<Claim> { new("client_id", clientId) };
        if (tenantId != null)
        {
            claims.Add(new Claim("tenant_id", tenantId));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"));
    }

    private static (JobTenantAccessGuard Guard, RecordingLogger Logger) Create(
        TenantAuthorizationOptions? options = null, ITenantHierarchyReader? reader = null)
    {
        var logger = new RecordingLogger();
        // A reader that knows the hierarchy: without one the guard adds a line about the missing reader.
        return (new JobTenantAccessGuard(Options.Create(options ?? new TenantAuthorizationOptions()), logger,
            reader ?? new ChildReader()), logger);
    }

    private static async Task AssertNoSubject(RecordingLogger logger, string expectedClient, string subject = Subject)
    {
        await Assert.That(logger.Lines.Count).IsGreaterThan(0);
        foreach (var line in logger.Lines)
        {
            await Assert.That(line.Contains(subject, StringComparison.Ordinal)).IsFalse();
            await Assert.That(line.Contains($"client '{expectedClient}'", StringComparison.Ordinal)).IsTrue();
        }
    }

    [Test]
    [Arguments(UserTokenTenantEnforcementMode.Enforce)]
    [Arguments(UserTokenTenantEnforcementMode.LogOnly)]
    public async Task UserToken_OfAnotherTenant_LogsTheClient_NeverTheSubject(UserTokenTenantEnforcementMode mode)
    {
        var (guard, logger) = Create(new TenantAuthorizationOptions { UserTokenEnforcement = mode });

        await guard.MayAccessJobAsync(UserToken(ForeignTenant, "octo-studio"), JobTenant, "job-1");

        await AssertNoSubject(logger, "octo-studio");
    }

    [Test]
    public async Task UserToken_ParentAdministrationGrant_LogsTheClient_NeverTheSubject()
    {
        var (guard, logger) = Create();

        await Assert.That(await guard.MayAccessJobAsync(UserToken(ParentTenant, "octo-cli"), JobTenant, "job-1"))
            .IsTrue();

        await AssertNoSubject(logger, "octo-cli");
    }

    [Test]
    public async Task InitiatorBoundJob_OfAnotherUser_LogsTheClient_NeverEitherSubject()
    {
        var (guard, logger) = Create();

        await Assert.That(await guard.MayAccessInitiatorBoundJobAsync(UserToken(JobTenant, "octo-studio"), JobTenant,
            "7700000000000000000000aa", "job-1")).IsFalse();

        await AssertNoSubject(logger, "octo-studio");
        await Assert.That(logger.Lines.Any(l => l.Contains("7700000000000000000000aa", StringComparison.Ordinal)))
            .IsFalse();
        await Assert.That(logger.Lines.Any(l => l.Contains("user token of client 'octo-studio'",
            StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task UserToken_WithoutClientId_IsNamedNone()
    {
        var (guard, logger) = Create(new TenantAuthorizationOptions
        {
            UserTokenEnforcement = UserTokenTenantEnforcementMode.LogOnly
        });

        await guard.MayAccessJobAsync(UserToken(ForeignTenant, null), JobTenant, "job-1");

        await AssertNoSubject(logger, "none");
    }

    [Test]
    [Arguments(ServiceTokenTenantEnforcementMode.Enforce)]
    [Arguments(ServiceTokenTenantEnforcementMode.LogOnly)]
    public async Task ClientCredentialsToken_OfAnotherTenant_LogsTheClient(ServiceTokenTenantEnforcementMode mode)
    {
        var (guard, logger) = Create(new TenantAuthorizationOptions { ServiceTokenEnforcement = mode });

        await guard.MayAccessJobAsync(ServiceToken("billing-service", ForeignTenant), JobTenant, "job-1");

        await AssertNoSubject(logger, "billing-service");
    }

    [Test]
    public async Task ClientCredentialsToken_InitiatorBoundJob_LogsTheClient()
    {
        var (guard, logger) = Create();

        await Assert.That(await guard.MayAccessInitiatorBoundJobAsync(ServiceToken("billing-service", JobTenant),
            JobTenant, Subject, "job-1")).IsFalse();

        await AssertNoSubject(logger, "billing-service");
        await Assert.That(logger.Lines.Any(l => l.Contains("service token of client 'billing-service'",
            StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task ClientCredentialsToken_AllowListedCrossTenant_LogsTheSanitizedClient()
    {
        var options = new TenantAuthorizationOptions
        {
            ServiceTokenEnforcement = ServiceTokenTenantEnforcementMode.Enforce
        };
        options.CrossTenantServiceClientIds.Add("billing-service");
        var (guard, logger) = Create(options);

        await Assert.That(await guard.MayAccessJobAsync(ServiceToken("billing-service", ForeignTenant), JobTenant,
            "job-1")).IsTrue();

        await AssertNoSubject(logger, "billing-service");
        await Assert.That(logger.Lines.Any(l => l.Contains("allow-listed", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task ClientCredentialsToken_HostileClientId_IsNamedNone()
    {
        var (guard, logger) = Create(new TenantAuthorizationOptions
        {
            ServiceTokenEnforcement = ServiceTokenTenantEnforcementMode.LogOnly
        });

        await guard.MayAccessJobAsync(ServiceToken("evil'client\nforged", ForeignTenant), JobTenant, "job-1");

        await AssertNoSubject(logger, "none");
        await Assert.That(logger.Lines.Any(l => l.Contains("evil", StringComparison.Ordinal))).IsFalse();
    }

    private sealed class ChildReader : ITenantHierarchyReader
    {
        public Task<bool> IsChildTenantAsync(string parentTenantId, string tenantId) =>
            Task.FromResult(parentTenantId == ParentTenant && tenantId == JobTenant);
    }

    private sealed class RecordingLogger : ILogger<JobTenantAccessGuard>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Add(formatter(state, exception));
    }
}
