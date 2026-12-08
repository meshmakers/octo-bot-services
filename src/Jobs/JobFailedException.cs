
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Backend.Jobs;

/// <summary>
///     Represents an exception when a job fails
/// </summary>
[Serializable]
public class JobFailedException : Exception
{
    /// <inheritdoc />
    public JobFailedException()
    {
    }

    /// <inheritdoc />
    public JobFailedException(string message) : base(message)
    {
    }

    /// <inheritdoc />
    public JobFailedException(string message, Exception? inner) : base(message, inner)
    {
    }

    internal static Exception ContentTypeNotSupported(string contentType)
    {
        return new JobFailedException($"File type '{contentType}' is not supported.");
    }

    internal static Exception NoModelFileInZip()
    {
        return new JobFailedException(
            "The zip archive contains no model file: expected an entry ending in .json, .yaml or .yml.");
    }

    internal static Exception ExportCallerContextMissing(string tenantId, string exportKind)
    {
        return new JobFailedException(
            $"The {exportKind} export for tenant '{tenantId}' carries no caller identity (subject id) and is refused: " +
            "an export runs with the data permissions of the user who requested it and never as the system. " +
            "The request was sent by an older asset repository build. Update the asset repository and request the export again.");
    }

    internal static Exception CacheStreamNotFound(string tenantId, string key)
    {
        return new JobFailedException($"No value of key '{key} in distribute cache for tenant '{tenantId}' found.");
    }

    /// <summary>The cause of an unexpected exception of a dump or restore job.</summary>
    internal const string InternalErrorText = "internal error, see the service log";

    /// <summary>
    ///     The job failure of a failed engine restore. A refusal of the restore check of service-managed models fails the
    ///     job with <see cref="JobErrorText.RefusalCause" />, rebuilt from an allow-list: none of the engine's free text reaches the
    ///     job error. It is followed by the tenant-notification warnings as <see cref="NotificationWarning" /> writes
    ///     them: a refusal after the existing tenant was dropped can come with a failed tenant-deleted notification,
    ///     whose recovery (ClearCache) must reach the administrator. A refusal is logged in full as an error. Every other
    ///     failure is reported as <see cref="CommandExecutionFailed" /> describes, followed by the same warnings.
    /// </summary>
    internal static Exception RestoreFailed(CommandResult commandResult, string tenantId, ILogger logger)
    {
        var error = commandResult.Error ?? string.Empty;
        if (!error.StartsWith(JobErrorText.RestoreSystemModelRefusedCode, StringComparison.Ordinal))
        {
            return CommandExecutionFailed(commandResult, tenantId, "Restore", "mongorestore", logger);
        }

        logger.LogError("Restore of tenant '{TenantId}' was refused: {CommandResult}", tenantId, commandResult);
        return new JobFailedException(WithNotificationWarnings(JobErrorText.RefusalCause(error, tenantId, commandResult),
            commandResult, tenantId));
    }

    /// <summary>
    ///     The job failure of a failed mongodump or mongorestore run: "&lt;operation&gt; failed in step &lt;step&gt;:
    ///     &lt;cause&gt;", where the cause is the tool's own error text reduced as <see cref="JobErrorText.ToolCause" /> says, followed
    ///     by the tenant-notification warnings as <see cref="NotificationWarning" /> writes them. The command line never
    ///     reaches the job error: its options name internal paths, the database host and the system account. The full
    ///     command result is logged as an error.
    /// </summary>
    internal static Exception CommandExecutionFailed(CommandResult commandResult, string tenantId, string operation,
        string step, ILogger logger)
    {
        logger.LogError("{Operation} of tenant '{TenantId}' failed in step {Step}: {CommandResult}", operation,
            tenantId, step, commandResult);

        return new JobFailedException(WithNotificationWarnings(
            $"{operation} failed in step {step}: {JobErrorText.ToolCause(commandResult.Error, commandResult)}", commandResult,
            tenantId));
    }

    /// <summary>
    ///     The job failure of an unexpected exception of a dump or restore job: its message (it can name paths, hosts or
    ///     accounts) never reaches the job error; the job logs the exception as an error.
    /// </summary>
    internal static JobFailedException InternalError(string operation) =>
        new($"{operation} failed: {InternalErrorText}");

    /// <summary>
    ///     The exception a dump or restore job fails with for <paramref name="exception" />: a
    ///     <see cref="JobFailedException" /> (built by the job from known text) and a cancellation stay as they are, every
    ///     other exception becomes <see cref="InternalError" />.
    /// </summary>
    internal static Exception ForJobError(Exception exception, string operation) =>
        exception is JobFailedException or OperationCanceledException ? exception : InternalError(operation);

    /// <summary>
    ///     The job-error form of a tenant-notification warning of the engine: a fixed text that names the tenant, which
    ///     notification failed and the recovery (run ClearCache). The engine's warning embeds the message of the
    ///     exception of the failed publish, which can name the bus host or account; the job logs the warning itself.
    /// </summary>
    internal static string NotificationWarning(string warning, string tenantId)
    {
        if (warning.Contains("tenant-created notification failed", StringComparison.Ordinal))
        {
            return $"Tenant '{tenantId}' was restored, but the tenant-created notification failed. The services have " +
                   "not set the tenant up: run ClearCache for the tenant.";
        }

        if (warning.Contains("tenant-deleted notification failed", StringComparison.Ordinal))
        {
            return $"Tenant '{tenantId}' was removed, but the tenant-deleted notification failed. The services may " +
                   "still hold the tenant's cached state: run ClearCache for the tenant.";
        }

        return $"A tenant notification of tenant '{tenantId}' failed: run ClearCache for the tenant.";
    }

    private static string WithNotificationWarnings(string message, CommandResult commandResult, string tenantId)
    {
        var warnings = Jobs.TenantNotificationWarnings.From(commandResult, tenantId);
        return warnings.Count == 0
            ? message
            : message + Environment.NewLine + string.Join(Environment.NewLine,
                warnings.Select(w => NotificationWarning(w, tenantId)));
    }
}
