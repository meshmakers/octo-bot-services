
using System.Text.RegularExpressions;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Backend.Jobs;

/// <summary>
///     Represents an exception when a job fails
/// </summary>
[Serializable]
public partial class JobFailedException : Exception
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

    /// <summary>
    ///     Stable error code at the start of the engine's restore failure when the service-managed CK models of the dump
    ///     (System, System.*) are not genuine published ones (engine-mongodb <c>RestoreSystemModelGuard.RefusalCode</c>).
    /// </summary>
    internal const string RestoreSystemModelRefusedCode = "RESTORE_SYSTEM_MODEL_REFUSED";

    /// <summary>The cause when the tool's error text holds nothing that may be shown.</summary>
    internal const string ToolErrorFallback = "the tool reported an error, see the service log";

    /// <summary>The cause of an unexpected exception of a dump or restore job.</summary>
    internal const string InternalErrorText = "internal error, see the service log";

    /// <summary>The engine's refusal when the check could not read the dump; the tool output follows it.</summary>
    private const string UnreadableDumpMarker = "the CK models of the dump could not be read for the check (";

    private const int MaxCauseLength = 200;

    /// <summary>
    ///     The job failure of a failed engine restore. A refusal of the restore check of service-managed models fails the
    ///     job with <see cref="RefusalCause" />, rebuilt from an allow-list: none of the engine's free text reaches the
    ///     job error. It is followed by the tenant-notification warnings as <see cref="NotificationWarning" /> writes
    ///     them: a refusal after the existing tenant was dropped can come with a failed tenant-deleted notification,
    ///     whose recovery (ClearCache) must reach the administrator. A refusal is logged in full as an error. Every other
    ///     failure is reported as <see cref="CommandExecutionFailed" /> describes, followed by the same warnings.
    /// </summary>
    internal static Exception RestoreFailed(CommandResult commandResult, string tenantId, ILogger logger)
    {
        var error = commandResult.Error ?? string.Empty;
        if (!error.StartsWith(RestoreSystemModelRefusedCode, StringComparison.Ordinal))
        {
            return CommandExecutionFailed(commandResult, tenantId, "Restore", "mongorestore", logger);
        }

        logger.LogError("Restore of tenant '{TenantId}' was refused: {CommandResult}", tenantId, commandResult);
        return new JobFailedException(WithNotificationWarnings(RefusalCause(error, tenantId, commandResult),
            commandResult, tenantId));
    }

    /// <summary>
    ///     The job-error form of the engine's refusal <paramref name="error" />, by an allow-list: the code
    ///     <see cref="RestoreSystemModelRefusedCode" /> and the tenant id of the job, then the cause of the tool error
    ///     when the check could not read the dump (reduced as <see cref="ToolCause" /> says), the fixed sentence when the
    ///     host cannot run the check, or per refused model its id (a service-managed model id with version) and its
    ///     reason tag of the known set with a fixed text per reason. The engine's detail texts and anything else are
    ///     dropped; the full refusal is in the service log.
    /// </summary>
    internal static string RefusalCause(string error, string tenantId, CommandResult? commandResult)
    {
        var head = $"{RestoreSystemModelRefusedCode}: the restore of tenant '{tenantId}' was refused before the attach";
        var marker = error.IndexOf(UnreadableDumpMarker, StringComparison.Ordinal);
        if (marker >= 0)
        {
            return $"{head}: {UnreadableDumpMarker}" +
                   $"{ToolCause(error[(marker + UnreadableDumpMarker.Length)..], commandResult)}).";
        }

        if (error.Contains(HostCannotCheckText, StringComparison.Ordinal))
        {
            return $"{head}: {HostCannotCheckText}";
        }

        var refusals = RefusedModel().Matches(error)
            .Select(m => (Model: m.Groups["model"].Success ? $"'{m.Groups["model"].Value}' " : string.Empty,
                Reason: m.Groups["reason"].Value))
            .Distinct()
            .Select(r => $"{r.Model}({r.Reason}): {RefusalReasonTexts[r.Reason]}.")
            .ToList();
        return refusals.Count == 0
            ? $"{head}. {RefusalSeeLog}"
            : $"{head}. {string.Join(" ", refusals)} {RefusalTrailer} {RefusalSeeLog}";
    }

    private const string HostCannotCheckText =
        "the service-managed CK models of the dump cannot be checked by this host.";

    private const string RefusalTrailer =
        "The tenant was not attached. A tenant restore accepts service-managed models (System, System.*) only as " +
        "published in the CK catalog.";

    private const string RefusalSeeLog = "The details are in the service log.";

    private static readonly IReadOnlyDictionary<string, string> RefusalReasonTexts = new Dictionary<string, string>
    {
        ["content_differs"] = "its content differs from the published model of the same id",
        ["unknown_version"] = "the CK catalog does not publish this version",
        ["higher_major"] = "its major version is higher than the highest published major",
        ["unknown_model"] = "the CK catalog publishes no version of this model",
        ["below_floor"] = "it is below the platform's security floor",
        ["target_not_published"] =
            "the platform's version it would be raised to is not published with identical content",
        ["inconsistent_rows"] = "the model records of the dump are inconsistent",
        ["multiple_versions"] = "the dump holds more than one version of this model",
        ["catalog_unavailable"] = "the CK catalog could not be read, so the model cannot be verified",
        ["system_tenant_unavailable"] = "the platform's versions (system tenant) could not be read",
        ["model_unreadable"] = "the service-managed CK models of the restored database could not be read",
        ["upgrade_failed"] = "raising it to the platform's version failed",
        ["dependency_unpublished"] = "it depends on a model the CK catalog does not publish"
    };

    /// <summary>
    ///     The job failure of a failed mongodump or mongorestore run: "&lt;operation&gt; failed in step &lt;step&gt;:
    ///     &lt;cause&gt;", where the cause is the tool's own error text reduced as <see cref="ToolCause" /> says, followed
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
            $"{operation} failed in step {step}: {ToolCause(commandResult.Error, commandResult)}", commandResult,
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

    /// <summary>
    ///     The cause in the tool error output <paramref name="toolError" />, by an allow-list: the last clause (after the
    ///     last ": ") of the tool's last <c>Failed:</c> line, else of its last line with a letter or digit, with the clause
    ///     before it when that is one plain word ("gzip: invalid header"). The cause ends before its first word that could
    ///     name an internal: a path or file name, a URI, a host or host:port, a quoted text, an assignment, the word after
    ///     "user", "account" or "login", an account the command names; a connective left dangling at the cut ("for",
    ///     "to", ...) is dropped. Nothing left: a fixed text; no output: the exit code.
    /// </summary>
    internal static string ToolCause(string? toolError, CommandResult? commandResult)
    {
        var lines = (toolError ?? string.Empty)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var failedLine = lines.Select(line => ToolFailedLine().Match(line)).LastOrDefault(match => match.Success);
        var toolLine = failedLine?.Groups["text"].Value
                       ?? lines.Select(line => ToolLogTimestamp().Replace(line, string.Empty))
                           .LastOrDefault(line => line.Any(char.IsLetterOrDigit));
        if (string.IsNullOrWhiteSpace(toolLine))
        {
            return commandResult == null ? ToolErrorFallback : $"exit code {commandResult.ExitCode}";
        }

        var accounts = AccountNames(commandResult?.Command).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var clauses = toolLine.Split(": ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var cause = SafeWords(clauses[^1].TrimEnd(' ', ',', ';', '[', ']', '{', '}', '(', ')'), accounts);
        if (cause == null)
        {
            return ToolErrorFallback;
        }

        if (clauses.Length > 1 && PlainWord().IsMatch(clauses[^2]) && !accounts.Contains(clauses[^2]))
        {
            cause = $"{clauses[^2]}: {cause}";
        }

        return cause;
    }

    private static string? SafeWords(string clause, IReadOnlySet<string> accounts)
    {
        var kept = new List<string>();
        var words = clause.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var word in words)
        {
            if ((kept.Count > 0 && AccountKeyword().IsMatch(kept[^1])) || !IsSafeWord(word, accounts))
            {
                break;
            }

            kept.Add(word);
        }

        while (kept.Count < words.Length && kept.Count > 0 && TrailingConnective().IsMatch(kept[^1]))
        {
            kept.RemoveAt(kept.Count - 1);
        }

        var text = string.Join(' ', kept).TrimEnd(',', ';', ':', '(', '-');
        if (text.Length > MaxCauseLength)
        {
            var cut = text.LastIndexOf(' ', MaxCauseLength);
            text = text[..(cut > 0 ? cut : MaxCauseLength)];
        }

        return text.Any(char.IsLetter) ? text : null;
    }

    private static bool IsSafeWord(string word, IReadOnlySet<string> accounts)
    {
        var bare = word.Trim('(', ')', ',', ';', '.', '!', '?');
        if (string.Equals(bare, "i/o", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return bare.Length == 0 || (!UnsafeWord().IsMatch(bare) && !accounts.Contains(bare));
    }

    private static IEnumerable<string> AccountNames(string? command)
    {
        if (string.IsNullOrEmpty(command))
        {
            return [];
        }

        return CommandUserOption().Matches(command).Select(m => m.Groups["user"].Value)
            .Concat(UriUser().Matches(command).Select(m => m.Groups["user"].Value))
            .Where(user => user.Any(char.IsLetterOrDigit))
            .Distinct(StringComparer.Ordinal);
    }

    private const string RefusedModelPattern =
        @"(?:'(?<model>System(?:\.[A-Za-z][A-Za-z0-9]*)*-\d+\.\d+\.\d+(?:-[0-9A-Za-z]+(?:\.[0-9A-Za-z]+)*)?)' )?" +
        @"\((?<reason>content_differs|unknown_version|higher_major|unknown_model|below_floor|target_not_published|" +
        @"inconsistent_rows|multiple_versions|catalog_unavailable|system_tenant_unavailable|model_unreadable|" +
        @"upgrade_failed|dependency_unpublished)\): ";

    [GeneratedRegex(RefusedModelPattern)]
    private static partial Regex RefusedModel();

    [GeneratedRegex(@"(?<!\w)Failed: (?<text>.*)$")]
    private static partial Regex ToolFailedLine();

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\S+\s+")]
    private static partial Regex ToolLogTimestamp();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_-]*$")]
    private static partial Regex PlainWord();

    [GeneratedRegex(@"^(?:user|username|account|login|principal)$", RegexOptions.IgnoreCase)]
    private static partial Regex AccountKeyword();

    [GeneratedRegex(@"^(?:for|to|of|on|at|in|from|with|as|by)$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingConnective();

    [GeneratedRegex(@"[/\\~@`'""%=:<>]|[A-Za-z0-9_-]\.[A-Za-z0-9_-]")]
    private static partial Regex UnsafeWord();

    [GeneratedRegex(@"--username[= ]['""]?(?<user>[^\s'""]+)")]
    private static partial Regex CommandUserOption();

    [GeneratedRegex(@"://(?<user>[^:@/\s]+)(?::[^@\s]*)?@")]
    private static partial Regex UriUser();
}
