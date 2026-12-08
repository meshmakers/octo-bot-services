using System.Text.RegularExpressions;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;
using Meshmakers.Octo.Runtime.Contracts.StreamData;

namespace Meshmakers.Octo.Backend.Jobs;

/// <summary>
///     Builds the parts of a job error that come from text the job does not own (a tool's error output, an engine
///     refusal, a storage reason) by an allow-list: only what cannot name an internal (path, URI, host, port, account,
///     quoted text) is kept. The full text belongs in the service log; <see cref="JobFailedException" /> logs it.
/// </summary>
internal static partial class JobErrorText
{
    /// <summary>
    ///     Stable error code at the start of the engine's restore failure when the service-managed CK models of the dump
    ///     (System, System.*) are not genuine published ones (engine-mongodb <c>RestoreSystemModelGuard.RefusalCode</c>).
    /// </summary>
    internal const string RestoreSystemModelRefusedCode = "RESTORE_SYSTEM_MODEL_REFUSED";

    /// <summary>The cause when the tool's error text holds nothing that may be shown.</summary>
    internal const string ToolErrorFallback = "the tool reported an error, see the service log";

    /// <summary>The engine's refusal when the check could not read the dump; the tool output follows it.</summary>
    private const string UnreadableDumpMarker = "the CK models of the dump could not be read for the check (";

    private const string HostCannotCheckText =
        "the service-managed CK models of the dump cannot be checked by this host.";

    private const string RefusalTrailer =
        "The tenant was not attached. A tenant restore accepts service-managed models (System, System.*) only as " +
        "published in the CK catalog.";

    private const string RefusalSeeLog = "The details are in the service log.";

    private const int MaxCauseLength = 200;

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

        var markerIndex = error.IndexOf(UnreadableDumpMarker, StringComparison.Ordinal);
        if (markerIndex >= 0)
        {
            var toolOutput = error[(markerIndex + UnreadableDumpMarker.Length)..];
            return $"{head}: {UnreadableDumpMarker}{ToolCause(toolOutput, commandResult)}).";
        }

        if (error.Contains(HostCannotCheckText, StringComparison.Ordinal))
        {
            return $"{head}: {HostCannotCheckText}";
        }

        var refusedModels = RefusedModelTexts(error);
        if (refusedModels.Count == 0)
        {
            return $"{head}. {RefusalSeeLog}";
        }

        return $"{head}. {string.Join(" ", refusedModels)} {RefusalTrailer} {RefusalSeeLog}";
    }

    /// <summary>
    ///     One fixed text per refused model of <paramref name="error" />: "'&lt;model id&gt;' (&lt;reason&gt;):
    ///     &lt;fixed text of the reason&gt;." (the model id is left out when the engine names none), each pair once.
    /// </summary>
    private static List<string> RefusedModelTexts(string error)
    {
        var texts = new List<string>();
        foreach (Match refusalMatch in RefusedModel().Matches(error))
        {
            var modelGroup = refusalMatch.Groups["model"];
            var model = modelGroup.Success ? $"'{modelGroup.Value}' " : string.Empty;
            var reason = refusalMatch.Groups["reason"].Value;
            var text = $"{model}({reason}): {RefusalReasonTexts[reason]}.";
            if (!texts.Contains(text))
            {
                texts.Add(text);
            }
        }

        return texts;
    }

    /// <summary>
    ///     The cause in the tool error output <paramref name="toolError" />, by an allow-list: the last clause (after the
    ///     last ": ") of the tool's last <c>Failed:</c> line, else of its last line with a letter or digit, with the clause
    ///     before it when that is one plain word ("gzip: invalid header"). The cause ends before its first word that could
    ///     name an internal: a path or file name, a URI, a host or host:port, a quoted text, an assignment, the word after
    ///     "user", "username", "account", "login" or "principal" (also "user(...)"), an account the command names; a
    ///     connective left dangling at the cut ("for", "to", ...) is dropped. When the clause before the cause ends with
    ///     one of those account keywords, the cause is the account itself and the fixed text is returned. Nothing left:
    ///     the fixed text <see cref="ToolErrorFallback" />; no output: the exit code.
    /// </summary>
    internal static string ToolCause(string? toolError, CommandResult? commandResult)
    {
        var toolLine = LastToolLine(toolError);
        if (string.IsNullOrWhiteSpace(toolLine))
        {
            return commandResult == null ? ToolErrorFallback : $"exit code {commandResult.ExitCode}";
        }

        var accounts = AccountNames(commandResult?.Command).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var clauses = toolLine.Split(": ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var lastClause = clauses[^1].TrimEnd(' ', ',', ';', '[', ']', '{', '}', '(', ')');
        var previousClause = clauses.Length > 1 ? clauses[^2] : null;

        if (previousClause != null && EndsWithAccountKeyword(previousClause))
        {
            return ToolErrorFallback;
        }

        var cause = SafeWords(lastClause, accounts);
        if (cause == null)
        {
            return ToolErrorFallback;
        }

        var previousIsPlainWord = previousClause != null && PlainWord().IsMatch(previousClause) &&
                                  !accounts.Contains(previousClause);
        return previousIsPlainWord ? $"{previousClause}: {cause}" : cause;
    }

    /// <summary>
    ///     The job-error form of a reason the storage or a reader gives (a staging area that cannot be used, a container
    ///     that cannot be read): the cause <see cref="ToolCause" /> keeps of it, without a final period, or
    ///     <see cref="ReasonInLogText" /> when nothing may be shown.
    /// </summary>
    internal static string ReasonCause(string? reason)
    {
        var cause = ToolCause(reason, null);
        return cause == ToolErrorFallback ? ReasonInLogText : cause.TrimEnd('.');
    }

    /// <summary>The cause when a reason holds nothing that may be shown.</summary>
    internal const string ReasonInLogText = "the reason is in the service log";

    /// <summary>
    ///     The job-error form of a native copy that is not ready, from its flags only: the storage's reason (which can
    ///     embed the database error and with it a node host or address) is never part of it.
    /// </summary>
    internal static string ReadinessCause(StagingCopyReadiness readiness) =>
        readiness.Supported
            ? "the storage cannot confirm that its job log filter (stats.jobs_log_filter) keeps COPY statements " +
              "out of sys.jobs_log"
            : "the storage has no native copy";

    /// <summary>
    ///     The job-error form of insufficient disk headroom, from its numbers only: how many storage nodes lack room
    ///     below the high disk watermark, the watermark when it is a plain size or percentage, what a node needs and the
    ///     room of the fullest refused node. Node names and the storage's reason never pass. Without node figures (the
    ///     nodes could not be asked) a fixed text.
    /// </summary>
    internal static string HeadroomCause(StagingDiskHeadroom headroom)
    {
        var refusedNodes = headroom.Nodes.Where(node => !node.Fits).ToList();
        if (refusedNodes.Count == 0)
        {
            return "the storage nodes could not be asked for their free space";
        }

        var neededBytes = refusedNodes.Max(node => node.NeededBytes);
        var smallestRoomBytes = Math.Max(0, refusedNodes.Min(node => node.RoomBytes));
        var watermark = refusedNodes[0].Watermark;
        var watermarkText = PlainWatermark().IsMatch(watermark) ? $" ({watermark})" : string.Empty;
        return $"{refusedNodes.Count} of {headroom.Nodes.Count} storage node(s) lack room below the high disk " +
               $"watermark{watermarkText}: a node needs about {GiB(neededBytes)} GiB, the fullest has room for " +
               $"{GiB(smallestRoomBytes)} GiB";
    }

    private static string GiB(long bytes) =>
        (bytes / (double)(1L << 30)).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    ///     The text of the tool's last <c>Failed:</c> line, else its last line with a letter or digit (without the log
    ///     timestamp), else <c>null</c>.
    /// </summary>
    private static string? LastToolLine(string? toolError)
    {
        var lines = (toolError ?? string.Empty)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        Match? lastFailedLine = null;
        foreach (var line in lines)
        {
            var failedLineMatch = ToolFailedLine().Match(line);
            if (failedLineMatch.Success)
            {
                lastFailedLine = failedLineMatch;
            }
        }

        if (lastFailedLine != null)
        {
            return lastFailedLine.Groups["text"].Value;
        }

        string? lastTextLine = null;
        foreach (var line in lines)
        {
            var withoutTimestamp = ToolLogTimestamp().Replace(line, string.Empty);
            if (withoutTimestamp.Any(char.IsLetterOrDigit))
            {
                lastTextLine = withoutTimestamp;
            }
        }

        return lastTextLine;
    }

    private static bool EndsWithAccountKeyword(string clause)
    {
        var words = clause.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length > 0 && AccountKeyword().IsMatch(Bare(words[^1]));
    }

    private static string? SafeWords(string clause, IReadOnlySet<string> accounts)
    {
        var kept = new List<string>();
        var words = clause.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var word in words)
        {
            var followsAccountKeyword = kept.Count > 0 && AccountKeyword().IsMatch(Bare(kept[^1]));
            if (followsAccountKeyword || !IsSafeWord(word, accounts))
            {
                break;
            }

            kept.Add(word);
        }

        var cutBeforeTheEnd = kept.Count < words.Length;
        while (cutBeforeTheEnd && kept.Count > 0 && TrailingConnective().IsMatch(kept[^1]))
        {
            kept.RemoveAt(kept.Count - 1);
        }

        var text = string.Join(' ', kept).TrimEnd(',', ';', ':', '(', '-');
        if (text.Length > MaxCauseLength)
        {
            var lastBlank = text.LastIndexOf(' ', MaxCauseLength);
            text = text[..(lastBlank > 0 ? lastBlank : MaxCauseLength)];
        }

        return text.Any(char.IsLetter) ? text : null;
    }

    private static bool IsSafeWord(string word, IReadOnlySet<string> accounts)
    {
        var bare = Bare(word);
        if (string.Equals(bare, "i/o", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (bare.Length == 0)
        {
            return true;
        }

        return !UnsafeWord().IsMatch(bare) && !AccountKeywordWithValue().IsMatch(bare) && !accounts.Contains(bare);
    }

    /// <summary>The word without the punctuation around it.</summary>
    private static string Bare(string word) => word.Trim('(', ')', ',', ';', '.', '!', '?');

    private static IEnumerable<string> AccountNames(string? command)
    {
        if (string.IsNullOrEmpty(command))
        {
            return [];
        }

        var optionUsers = CommandUserOption().Matches(command).Select(userMatch => userMatch.Groups["user"].Value);
        var uriUsers = UriUser().Matches(command).Select(userMatch => userMatch.Groups["user"].Value);
        return optionUsers.Concat(uriUsers)
            .Where(user => user.Any(char.IsLetterOrDigit))
            .Distinct(StringComparer.Ordinal);
    }

    private const string RefusedModelPattern =
        @"(?:'(?<model>System(?:\.[A-Za-z][A-Za-z0-9]*)*-\d+\.\d+\.\d+(?:-[0-9A-Za-z]+(?:\.[0-9A-Za-z]+)*)?)' )?" +
        @"\((?<reason>content_differs|unknown_version|higher_major|unknown_model|below_floor|target_not_published|" +
        @"inconsistent_rows|multiple_versions|catalog_unavailable|system_tenant_unavailable|model_unreadable|" +
        @"upgrade_failed|dependency_unpublished)\): ";

    private const string AccountKeywords = "user|username|account|login|principal";

    /// <summary>A refused model of an engine refusal: optional quoted model id, then the reason tag.</summary>
    [GeneratedRegex(RefusedModelPattern)]
    private static partial Regex RefusedModel();

    /// <summary>A tool line with "Failed: "; the text after it.</summary>
    [GeneratedRegex(@"(?<!\w)Failed: (?<text>.*)$")]
    private static partial Regex ToolFailedLine();

    /// <summary>The ISO timestamp at the start of a mongodump or mongorestore log line.</summary>
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\S+\s+")]
    private static partial Regex ToolLogTimestamp();

    /// <summary>One word of letters, digits, "_" and "-" ("gzip").</summary>
    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_-]*$")]
    private static partial Regex PlainWord();

    /// <summary>A word after which an account name follows.</summary>
    [GeneratedRegex($"^(?:{AccountKeywords})$", RegexOptions.IgnoreCase)]
    private static partial Regex AccountKeyword();

    /// <summary>An account keyword with the account glued to it in brackets ("user(alice)").</summary>
    [GeneratedRegex($@"^(?:{AccountKeywords})[(\[]", RegexOptions.IgnoreCase)]
    private static partial Regex AccountKeywordWithValue();

    /// <summary>A disk watermark as a percentage or a size ("90%", "100gb").</summary>
    [GeneratedRegex(@"^\d{1,3}(?:\.\d{1,2})?(?:%|[kmgtp]?b)$", RegexOptions.IgnoreCase)]
    private static partial Regex PlainWatermark();

    /// <summary>A connective that is dropped when the cut leaves it at the end.</summary>
    [GeneratedRegex(@"^(?:for|to|of|on|at|in|from|with|as|by)$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingConnective();

    /// <summary>A word that could name a path, URI, host, host:port, quoted text or assignment.</summary>
    [GeneratedRegex(@"[/\\~@`'""%=:<>]|[A-Za-z0-9_-]\.[A-Za-z0-9_-]")]
    private static partial Regex UnsafeWord();

    /// <summary>The account of a "--username" option of a command line.</summary>
    [GeneratedRegex(@"--username[= ]['""]?(?<user>[^\s'""]+)")]
    private static partial Regex CommandUserOption();

    /// <summary>The user part of a URI with credentials ("scheme://user:password@host").</summary>
    [GeneratedRegex(@"://(?<user>[^:@/\s]+)(?::[^@\s]*)?@")]
    private static partial Regex UriUser();
}
