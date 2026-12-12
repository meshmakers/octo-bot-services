using System.Net;
using System.Text.Json;
using Meshmakers.Octo.Backend.Jobs.Jobs;

namespace Meshmakers.Octo.Backend.Jobs.Tests.Api;

/// <summary>
///     The run-fixup-scripts route and the fixup scripts switch (<c>Bot:FixupScripts:Enabled</c>). Invariant: while the
///     switch is not exactly <c>true</c>, no request of any caller enqueues a fixup run; the refusal is a coded
///     <c>400</c>, not a server error. The role gate still answers first, so a caller without
///     <c>TenantManagement</c> learns nothing about the switch.
/// </summary>
internal class FixupScriptsSwitchApiTests
{
    private const string Child = JobsApiTestHost.Child;
    private const string Route = $"/{Child}/v1/jobs/run-fixup-scripts";

    /// <summary>
    ///     Abuse case: an enabled fixup planted by a user with only a data role waits in the tenant; a tenant
    ///     administrator starts the routine fixup run. With the switch off (or set to anything but <c>true</c>) the run
    ///     is refused before a job exists, so no script can run.
    /// </summary>
    [Test]
    [Arguments("false")]
    [Arguments("False")]
    [Arguments("")]
    [Arguments("1")]
    [Arguments("yes")]
    [Arguments("ture")]
    public async Task AdminRun_SwitchNotTrue_Is400FixupScriptsDisabled_AndEnqueuesNothing(string value)
    {
        using var host = await JobsApiTestHost.StartWithFixupScriptsAsync(value);
        host.ResetJobClient();

        var response = await host.PostAsync(Route, JobsApiTestHost.UserToken(Child));

        await AssertRefusedAsync(host, response);
    }

    /// <summary>Abuse case: the configuration has no value for the switch at all - treated as off (fail closed).</summary>
    [Test]
    public async Task AdminRun_SwitchMissing_Is400FixupScriptsDisabled_AndEnqueuesNothing()
    {
        using var host = await JobsApiTestHost.StartWithFixupScriptsAsync(null);
        host.ResetJobClient();

        var response = await host.PostAsync(Route, JobsApiTestHost.UserToken(Child));

        await AssertRefusedAsync(host, response);
    }

    /// <summary>A service token of a tenant administrator client is refused the same way.</summary>
    [Test]
    public async Task ServiceRun_SwitchOff_Is400FixupScriptsDisabled_AndEnqueuesNothing()
    {
        using var host = await JobsApiTestHost.StartWithFixupScriptsAsync("false");
        host.ResetJobClient();

        var response = await host.PostAsync(Route, JobsApiTestHost.ServiceToken(Child));

        await AssertRefusedAsync(host, response);
    }

    /// <summary>The role gate answers before the switch: without TenantManagement it stays 403.</summary>
    [Test]
    public async Task RunWithoutRole_SwitchOff_StaysForbidden_AndEnqueuesNothing()
    {
        using var host = await JobsApiTestHost.StartWithFixupScriptsAsync("false");
        host.ResetJobClient();

        var response = await host.PostAsync(Route, JobsApiTestHost.UserTokenWithRoles(Child));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(host.EnqueuedJobCount).IsEqualTo(0);
    }

    /// <summary>Switched on, the run behaves as before: one fixup job for the route's tenant.</summary>
    [Test]
    [Arguments("true")]
    [Arguments("True")]
    [Arguments(" TRUE ")]
    public async Task AdminRun_SwitchOn_EnqueuesTheFixupJob(string value)
    {
        using var host = await JobsApiTestHost.StartWithFixupScriptsAsync(value);
        host.ResetJobClient();

        var response = await host.PostAsync(Route, JobsApiTestHost.UserToken(Child));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(host.EnqueuedJobCount).IsEqualTo(1);
        var job = host.LastEnqueuedJob();
        await Assert.That(job.Type).IsEqualTo(typeof(IRunFixupJob));
        await Assert.That(job.Args[0]).IsEqualTo(Child);
    }

    private static async Task AssertRefusedAsync(JobsApiTestHost host, HttpResponseMessage response)
    {
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        await Assert.That(document.RootElement.GetProperty("statusDescription").GetString())
            .IsEqualTo("FixupScriptsDisabled");
        await Assert.That(host.EnqueuedJobCount).IsEqualTo(0);
    }
}
