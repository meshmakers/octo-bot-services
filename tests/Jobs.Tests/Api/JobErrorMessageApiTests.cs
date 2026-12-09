using System.Net;

namespace Meshmakers.Octo.Backend.Jobs.Tests.Api;

/// <summary>
///     A failed job's error reaches API clients only as the message of the exception the job failed with. Hangfire also
///     stores <c>ExceptionDetails</c> (type, stack trace and inner exceptions), which can name paths, hosts and
///     accounts; no job route returns it.
/// </summary>
internal class JobErrorMessageApiTests
{
    private const string Child = JobsApiTestHost.Child;
    private const string JobId = "6512a1b2c3d4e5f60102bbbb";

    private const string JobError =
        "The native dump of archive 'ec01' of tenant 'childtenant' failed: the staging copy failed.";

    private const string InnerText =
        "Could not open '/var/octo/staging/ec01.parquet' on db-host.internal:5432 as user octo-system-admin";

    private static async Task<JobsApiTestHost> StartWithFailedDumpAsync()
    {
        var host = await JobsApiTestHost.StartAsync();
        var response = await host.PostAsync($"/{Child}/v1/jobs/dump-repository", JobsApiTestHost.UserToken(Child));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        host.SeedFailedJob(JobId, host.LastEnqueuedJob(),
            new JobFailedException(JobError, new IOException(InnerText)));
        return host;
    }

    [Test]
    public async Task InnerExceptionOfAFailedJob_JobStatus_CarriesOnlyTheJobErrorMessage()
    {
        using var host = await StartWithFailedDumpAsync();

        var response = await host.GetAsync($"/system/v1/jobs?id={JobId}", JobsApiTestHost.UserToken(Child));
        var body = await response.Content.ReadAsStringAsync();

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(body).Contains("the staging copy failed");
        foreach (var internalDetail in new[]
                 {
                     "/var/octo", "db-host", "5432", "octo-system-admin", "IOException", "JobFailedException",
                     " at Meshmakers"
                 })
        {
            await Assert.That(body).DoesNotContain(internalDetail);
        }
    }

    [Test]
    public async Task InnerExceptionOfAFailedJob_Download_CarriesOnlyTheJobErrorMessage()
    {
        using var host = await StartWithFailedDumpAsync();

        var response = await host.GetAsync($"/{Child}/v1/jobs/download?id={JobId}", JobsApiTestHost.UserToken(Child));
        var body = await response.Content.ReadAsStringAsync();

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(body).Contains("the staging copy failed");
        foreach (var internalDetail in new[]
                 {
                     "/var/octo", "db-host", "5432", "octo-system-admin", "IOException", "JobFailedException",
                     " at Meshmakers"
                 })
        {
            await Assert.That(body).DoesNotContain(internalDetail);
        }
    }
}
