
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

    /// <summary>
    ///     The job failure of a failed engine restore. A refusal of the restore check of service-managed models fails the
    ///     job with the engine's message (it names model, version and reason, never model content; nothing was
    ///     attached), with internals replaced (<see cref="WithoutInternals" />): when the check could not read the dump, the
    ///     engine embeds the tool's error output, which can name the archive path. The message is followed by the
    ///     engine's tenant-notification warnings: a refusal after the existing tenant was dropped can come with a failed
    ///     tenant-deleted notification, whose recovery (ClearCache) must reach the administrator. A refusal whose text had
    ///     to be changed is logged in full as an error. Every other failure is reported as
    ///     <see cref="CommandExecutionFailed" /> describes, followed by the same warnings.
    /// </summary>
    internal static Exception RestoreFailed(CommandResult commandResult, string tenantId, ILogger logger)
    {
        if (commandResult.Error.StartsWith(RestoreSystemModelRefusedCode, StringComparison.Ordinal))
        {
            var message = WithNotificationWarnings(WithoutInternals(commandResult.Error, commandResult), commandResult,
                tenantId);
            if (!string.Equals(message, WithNotificationWarnings(commandResult.Error, commandResult, tenantId, false),
                    StringComparison.Ordinal))
            {
                logger.LogError("Restore of tenant '{TenantId}' was refused: {CommandResult}", tenantId,
                    commandResult);
            }

            return new JobFailedException(message);
        }

        return CommandExecutionFailed(commandResult, tenantId, "Restore", "mongorestore", logger);
    }

    /// <summary>
    ///     The job failure of a failed mongodump or mongorestore run: the operation, the failing step and the tool's own
    ///     error text (its last <c>Failed:</c> line, also inside the engine's staging-restore message, else the last line of
    ///     its error output that is not only punctuation; internals replaced as <see cref="WithoutInternals" /> says), followed by
    ///     the engine's tenant-notification warnings. The command line never reaches the job error: its options name
    ///     internal paths, the database host and the system account. The full command result is logged as an error.
    /// </summary>
    internal static Exception CommandExecutionFailed(CommandResult commandResult, string tenantId, string operation,
        string step, ILogger logger)
    {
        logger.LogError("{Operation} of tenant '{TenantId}' failed in step {Step}: {CommandResult}", operation,
            tenantId, step, commandResult);

        return new JobFailedException(WithNotificationWarnings(
            $"{operation} failed in step {step}: {ToolErrorText(commandResult)}", commandResult, tenantId));
    }

    private static string WithNotificationWarnings(string message, CommandResult commandResult, string tenantId,
        bool withoutInternals = true)
    {
        var warnings = Jobs.TenantNotificationWarnings.From(commandResult, tenantId);
        return warnings.Count == 0
            ? message
            : message + Environment.NewLine + string.Join(Environment.NewLine,
                withoutInternals ? warnings.Select(w => WithoutInternals(w, commandResult)) : warnings);
    }

    private static string ToolErrorText(CommandResult commandResult)
    {
        var lines = (commandResult.Error ?? string.Empty)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var toolLine = lines.Select(line => ToolFailedLine().Match(line)).LastOrDefault(match => match.Success)?.Value
                       ?? lines.Select(line => ToolLogTimestamp().Replace(line, string.Empty))
                           .LastOrDefault(line => line.Any(char.IsLetterOrDigit));
        if (string.IsNullOrEmpty(toolLine))
        {
            return $"exit code {commandResult.ExitCode}";
        }

        return WithoutInternals(toolLine, commandResult);
    }

    /// <summary>
    ///     <paramref name="message" /> without internals: connection strings and other URIs, file system paths (also
    ///     unquoted ones whose folder names contain spaces) and the accounts the command of
    ///     <paramref name="commandResult" /> names (<c>--username</c>, the user of a URI).
    /// </summary>
    internal static string WithoutInternals(string message, CommandResult? commandResult)
    {
        var text = ConnectionString().Replace(message, "<connection string>");
        text = OtherUri().Replace(text, "<uri>");
        text = QuotedPath().Replace(text, "${quote}<path>${quote}");
        text = UnquotedPath().Replace(text, "<path>");
        foreach (var account in AccountNames(commandResult?.Command))
        {
            text = Regex.Replace(text, $@"(?<![\w.@-]){Regex.Escape(account)}(?![\w.@-])", "<account>");
        }

        return text;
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

    [GeneratedRegex(@"(?<!\w)Failed: .*$")]
    private static partial Regex ToolFailedLine();

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\S+\s+")]
    private static partial Regex ToolLogTimestamp();

    [GeneratedRegex(@"mongodb(?:\+srv)?://\S+", RegexOptions.IgnoreCase)]
    private static partial Regex ConnectionString();

    [GeneratedRegex(@"(?<quote>['""`])(?:[A-Za-z]:[\\/]|\\\\|/)(?:(?!\k<quote>).)*\k<quote>")]
    private static partial Regex QuotedPath();

    [GeneratedRegex(@"(?<![\w<])(?:[A-Za-z]:[\\/]|\\\\|/)[^\s'""`:,;]+(?: +[^\s'""`:,;]*[\\/][^\s'""`:,;]*)*")]
    private static partial Regex UnquotedPath();

    [GeneratedRegex(@"\b[A-Za-z][A-Za-z0-9+.\-]*://\S+")]
    private static partial Regex OtherUri();

    [GeneratedRegex(@"--username[= ]['""]?(?<user>[^\s'""]+)")]
    private static partial Regex CommandUserOption();

    [GeneratedRegex(@"://(?<user>[^:@/\s]+)(?::[^@\s]*)?@")]
    private static partial Regex UriUser();
}