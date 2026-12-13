using Hangfire.Storage.Monitoring;
using Meshmakers.Octo.Backend.BotServices.Services;

namespace Meshmakers.Octo.Backend.BotServices.Methods;

/// <summary>Declared errors and error parameters the job methods of the bot service share (AB#8447).</summary>
public static class BotJobMethodErrors
{
    /// <summary>Declared error of Restore-1 and ImportArchiveData-1: the upload is not usable.</summary>
    public const string UploadNotFound = "UPLOAD_NOT_FOUND";

    /// <summary>Error parameter naming the Hangfire job.</summary>
    public const string JobIdParameter = JobOperationRelay.JobIdParameter;

    /// <summary>Error parameter with the exception message of a failed job (as the REST job status returns it).</summary>
    public const string MessageParameter = "message";

    /// <summary>Longest <see cref="MessageParameter" /> value; a longer exception message is cut.</summary>
    internal const int MaxMessageLength = 2000;

    /// <summary>Error parameter with a reason the caller can act on.</summary>
    public const string ReasonParameter = "reason";

    /// <summary><see cref="ReasonParameter" /> of <see cref="UploadNotFound" />: no upload with this id for the tenant.</summary>
    public const string UploadMissingReason = "not-found";

    /// <summary><see cref="ReasonParameter" /> of <see cref="UploadNotFound" />: the tus upload is not complete.</summary>
    public const string UploadIncompleteReason = "incomplete";

    /// <summary><see cref="ReasonParameter" /> of <see cref="UploadNotFound" />: the upload is empty.</summary>
    public const string UploadEmptyReason = "empty";

    /// <summary>
    ///     <see cref="ReasonParameter" /> of <see cref="UploadNotFound" />: the upload is larger than the import accepts
    ///     (ImportCk-1 30,000,000 bytes, ImportRt-1 300,000,000 bytes, as the REST imports; AB#10950).
    /// </summary>
    public const string UploadTooLargeReason = "too-large";

    /// <summary>
    ///     <see cref="ReasonParameter" /> of a failed job: it did not start because another job of the same kind held the
    ///     lock for longer than the lock timeout (10 min); try again later.
    /// </summary>
    public const string AnotherJobRunningReason = "another-job-running";

    /// <summary><see cref="ReasonParameter" /> of a failed job: the job no longer exists in the job storage.</summary>
    public const string JobMissingReason = "job-missing";

    /// <summary>The reason parameter of an <see cref="UploadNotFound" /> answer.</summary>
    public static (string Name, string Value) UploadReason(StagedUploadProblem problem) =>
        (ReasonParameter, problem switch
        {
            StagedUploadProblem.Incomplete => UploadIncompleteReason,
            StagedUploadProblem.Empty => UploadEmptyReason,
            StagedUploadProblem.TooLarge => UploadTooLargeReason,
            _ => UploadMissingReason
        });

    /// <summary>
    ///     The parameters of a failed or interrupted job: the job id and, when known, a reason or the job's exception
    ///     message.
    /// </summary>
    internal static (string Name, string Value)[] FailureParameters(JobOperationEnd end, string jobId) =>
        end.Kind switch
        {
            JobOperationEndKind.LockTimeout => [(JobIdParameter, jobId), (ReasonParameter, AnotherJobRunningReason)],
            JobOperationEndKind.Missing => [(JobIdParameter, jobId), (ReasonParameter, JobMissingReason)],
            JobOperationEndKind.Failed when JobFailureMessage(end.Details) is { } message =>
                [(JobIdParameter, jobId), (MessageParameter, message)],
            _ => [(JobIdParameter, jobId)]
        };

    /// <summary>
    ///     The exception message of the job's latest <c>Failed</c> state, cut to <see cref="MaxMessageLength" />;
    ///     <c>null</c> when there is none. The REST job status (<c>{tenantId}/v1/Jobs/{id}</c>) returns the same text
    ///     to the same caller, so the method path tells as much as the REST path (AB#10950).
    /// </summary>
    internal static string? JobFailureMessage(JobDetailsDto? details)
    {
        var failed = details?.History?.FirstOrDefault(h =>
            h.StateName == "Failed" && h.Data != null && h.Data.ContainsKey("ExceptionMessage"));
        if (failed == null || !failed.Data.TryGetValue("ExceptionMessage", out var message) ||
            string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        return message.Length <= MaxMessageLength ? message : message[..MaxMessageLength];
    }
}

/// <summary>
///     Options of the restore and archive data methods (section <c>Methods:BotJobs</c>, env
///     <c>OCTO_Methods__BotJobs__*</c>; AB#8447). The dump keeps <see cref="RepositoryDumpMethodOptions" />.
/// </summary>
public sealed class BotJobMethodOptions
{
    /// <summary>Configuration section.</summary>
    public const string SectionName = "Methods:BotJobs";

    /// <summary>How often the work reads the job state and progress. Default 2 s, at least 100 ms.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);
}
