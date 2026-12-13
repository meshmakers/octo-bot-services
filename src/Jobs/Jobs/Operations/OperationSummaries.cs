using System.Text.Json;

namespace Meshmakers.Octo.Backend.Jobs.Jobs.Operations;

/// <summary>Stage codes of a restore started by <c>System.Bot/TenantRepository.Restore-1</c> (AB#8447).</summary>
public static class RestoreStages
{
    /// <summary>The job is enqueued and waits for a worker.</summary>
    public const string Queued = DumpStages.Queued;

    /// <summary>The uploaded backup is read from the artifact store (assembled from its tus parts when needed).</summary>
    public const string PreparingUpload = "PREPARING_UPLOAD";

    /// <summary>mongorestore replaces the tenant database.</summary>
    public const string RestoringDatabase = "RESTORING_DATABASE";

    /// <summary>The archives of the backup are restored; parameters <c>archive</c> and <c>archiveCount</c>.</summary>
    public const string RestoringArchives = "RESTORING_ARCHIVES";

    /// <summary>The post-restore secret sweep runs (AB#5539).</summary>
    public const string SweepingSecrets = "SWEEPING_SECRETS";
}

/// <summary>Stage codes of the archive data export and import methods (AB#8447).</summary>
public static class ArchiveDataStages
{
    /// <summary>The job is enqueued and waits for a worker.</summary>
    public const string Queued = DumpStages.Queued;

    /// <summary>The upload is read from the artifact store and the schema of the target archive is checked.</summary>
    public const string Validating = "VALIDATING";

    /// <summary>Rows are written to the export file; parameter <c>rows</c> (rows so far).</summary>
    public const string ExportingRows = "EXPORTING_ROWS";

    /// <summary>Rows are imported into the archive; parameter <c>rows</c> (rows read so far).</summary>
    public const string ImportingRows = "IMPORTING_ROWS";

    /// <summary>The imported window of a rollup archive is frozen.</summary>
    public const string FreezingRollupWindow = "FREEZING_ROLLUP_WINDOW";

    /// <summary>
    ///     Progress of a row pump: no percentage (the total is not known before the end), the stage and the rows so far.
    /// </summary>
    public static DumpProgress Rows(string stageCode, long rows) =>
        new(-1, stageCode, new Dictionary<string, string>
        {
            ["rows"] = rows.ToString(System.Globalization.CultureInfo.InvariantCulture)
        });

    /// <summary>Rows between two progress reports of a row pump.</summary>
    public const int ReportEveryRows = 10_000;
}

/// <summary>
///     The result summary a restore started by a method writes as the job parameter
///     <see cref="OperationJobParameters.Result" /> (AB#8447); the handler turns it into
///     <c>System.Bot/RepositoryRestoreResult</c>. Counts, and since AB#10950 the details the job API reports
///     (<c>system/v1/jobs</c>: failed archives, rollups that could not be checked, warning texts) with the same rules, so the
///     CLI and MCP report through the method exactly as through the job API. Never a secret or a value.
/// </summary>
/// <param name="ArchiveCount">Archives of the backup that were handled (restored, skipped or failed).</param>
/// <param name="FailedArchiveCount">Archives that could not be restored.</param>
/// <param name="SecretsToReEnterCount">Secrets the post-restore sweep could not read.</param>
/// <param name="ClearCacheRequired">
///     A tenant notification failed after the restore committed: run ClearCache for the tenant. The warning texts are in
///     <paramref name="Warnings" />.
/// </param>
/// <param name="FailedArchives">The archives that could not be restored, with the (redacted) reason; <c>null</c> in a summary written before AB#10950.</param>
/// <param name="NotCheckedRollups">The rollups the post-restore reconcile could not check; <c>null</c> in a summary written before AB#10950.</param>
/// <param name="Warnings">The warning texts of the restore; <c>null</c> in a summary written before AB#10950.</param>
public sealed record RestoreOperationSummary(int ArchiveCount, int FailedArchiveCount, int SecretsToReEnterCount,
    bool ClearCacheRequired = false, IReadOnlyList<RestoreFailedArchiveSummary>? FailedArchives = null,
    IReadOnlyList<RestoreNotCheckedRollupSummary>? NotCheckedRollups = null, IReadOnlyList<string>? Warnings = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    ///     The summary of a restore result. The lists follow the rules of the job API's restore outcome
    ///     (<c>BotServices/Controllers/RestoreOutcome</c>): the reconcile's failed archives first, then every archive whose
    ///     outcome is <c>Failed</c> and is not listed yet; the reconcile's not-checked rollups, plus one blocking
    ///     <c>ReconcileFailed</c> entry when the reconcile did not finish and nothing else explains it; the non-empty
    ///     notification warnings.
    /// </summary>
    public static RestoreOperationSummary From(RestoreRepositoryResult result)
    {
        var reconcile = result.RollupReconcile;
        var failed = (reconcile?.FailedArchives ?? [])
            .Select(f => new RestoreFailedArchiveSummary(f.ArchiveRtId, f.Reason)).ToList();
        var listed = failed.Select(f => f.ArchiveRtId).ToHashSet(StringComparer.Ordinal);
        failed.AddRange(result.Archives
            .Where(a => string.Equals(a.Outcome, "Failed", StringComparison.Ordinal) && listed.Add(a.RtId))
            .Select(a => new RestoreFailedArchiveSummary(a.RtId, a.Detail)));
        var notChecked = (reconcile?.NotCheckedRollups ?? [])
            .Select(n => new RestoreNotCheckedRollupSummary(n.RollupRtId, n.Cause, n.Reason, n.IsBlocking)).ToList();
        if (reconcile is { Ok: false } && failed.Count == 0 && !notChecked.Any(n => n.IsBlocking))
        {
            notChecked.Add(new RestoreNotCheckedRollupSummary(string.Empty, "ReconcileFailed",
                string.IsNullOrWhiteSpace(reconcile.FailedStep)
                    ? "the rollup reconcile did not finish"
                    : reconcile.FailedStep, true));
        }

        var warnings = result.NotificationWarnings.Where(w => !string.IsNullOrWhiteSpace(w)).ToList();
        return new RestoreOperationSummary(result.Archives.Count,
            result.Archives.Count(a => string.Equals(a.Outcome, "Failed", StringComparison.Ordinal)),
            result.SecretSweep?.SecretsToReEnter.Count ?? 0,
            result.NotificationWarnings.Count > 0, failed, notChecked, warnings);
    }

    /// <summary>Serializes the summary for the job parameter.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    /// <summary>Reads a summary written by <see cref="ToJson" />; <c>null</c> for an empty or unreadable value.</summary>
    public static RestoreOperationSummary? FromJson(string? json) => OperationSummaryJson.Read<RestoreOperationSummary>(json);
}

/// <summary>An archive of a restored backup that could not be restored (AB#10950).</summary>
/// <param name="ArchiveRtId">Runtime id of the archive.</param>
/// <param name="Reason">The (redacted) reason, may be empty.</param>
public sealed record RestoreFailedArchiveSummary(string ArchiveRtId, string? Reason);

/// <summary>A rollup the post-restore reconcile could not check (AB#10950).</summary>
/// <param name="RollupRtId">Runtime id of the rollup; empty for the <c>ReconcileFailed</c> entry.</param>
/// <param name="Cause">NoLiveTable, NeverActivated, Disabled, SourceMissing, ArchiveFailed or ReconcileFailed.</param>
/// <param name="Reason">An English text for logs and the CLI (redacted).</param>
/// <param name="IsBlocking">True when the gap keeps the restore-reconcile marker set.</param>
public sealed record RestoreNotCheckedRollupSummary(string RollupRtId, string Cause, string? Reason, bool IsBlocking);

/// <summary>
///     The result summary of an archive data export or import started by a method (AB#8447): the rows written to the
///     export file or read from the import file.
/// </summary>
/// <param name="RowCount">Rows written (export) or read (import).</param>
public sealed record ArchiveDataOperationSummary(long RowCount)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Serializes the summary for the job parameter.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    /// <summary>Reads a summary written by <see cref="ToJson" />; <c>null</c> for an empty or unreadable value.</summary>
    public static ArchiveDataOperationSummary? FromJson(string? json) =>
        OperationSummaryJson.Read<ArchiveDataOperationSummary>(json);
}

internal static class OperationSummaryJson
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static T? Read<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
