using System.Text.Json;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;

namespace Meshmakers.Octo.Backend.BotServices.Controllers;

/// <summary>
///     Reads the outcome of a restore from the stored job result (AB#6969): the job state stays <c>Succeeded</c> (concept
///     decision 4), but a restore whose archives failed or whose rollups could not be checked must not look like a plain
///     success to the CLI. Results of other job kinds (a file reference, a dump) are left alone.
///     A restore whose tenant notification failed after the commit (the services may not have set the restored tenant up)
///     is <c>SucceededWithWarnings</c> as well, and its warnings, which name the recovery (run ClearCache for the tenant), go
///     into <see cref="JobDto.Warnings" />, one entry each, and joined into <see cref="JobDto.Reason" /> for clients that do
///     not read the list yet.
/// </summary>
internal static class RestoreOutcome
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    /// <summary>
    ///     Sets <see cref="JobDto.Outcome" />, <see cref="JobDto.FailedArchives" />, <see cref="JobDto.NotCheckedRollups" /> and
    ///     <see cref="JobDto.Warnings" />
    ///     from the serialized job result when it is a restore result; does nothing otherwise.
    /// </summary>
    public static void Apply(JobDto dto, string? resultJson)
    {
        if (string.IsNullOrWhiteSpace(resultJson) || !resultJson.TrimStart().StartsWith('{'))
        {
            return;
        }

        RestoreResultShape? result;
        try
        {
            result = JsonSerializer.Deserialize<RestoreResultShape>(resultJson, Options);
        }
        catch (JsonException)
        {
            return;
        }

        var notificationWarnings = (result?.NotificationWarnings ?? [])
            .Where(w => !string.IsNullOrWhiteSpace(w)).ToList();
        if (result is null || (result.Archives is null && result.RollupReconcile is null &&
                               result.BackupFormatVersion is null && notificationWarnings.Count == 0))
        {
            return;
        }

        var reconcile = result.RollupReconcile;
        var failed = (reconcile?.FailedArchives ?? [])
            .Select(f => new JobFailedArchiveDto(f.ArchiveRtId ?? string.Empty, f.Reason)).ToList();

        // The reconcile is absent when the data store has no rollup validation, yet an archive can still have failed:
        // the per-archive outcomes are the source of truth, the reconcile list only adds to them.
        var listed = failed.Select(f => f.ArchiveRtId).ToHashSet(StringComparer.Ordinal);
        failed.AddRange((result.Archives ?? [])
            .Where(a => string.Equals(a.Outcome, "Failed", StringComparison.Ordinal) &&
                        listed.Add(a.RtId ?? string.Empty))
            .Select(a => new JobFailedArchiveDto(a.RtId ?? string.Empty, a.Detail)));
        var notChecked = (reconcile?.NotCheckedRollups ?? [])
            .Select(n => new JobNotCheckedRollupDto(n.RollupRtId ?? string.Empty, n.Cause ?? string.Empty, n.Reason,
                n.IsBlocking)).ToList();
        if (reconcile is { Ok: false } && failed.Count == 0 && !notChecked.Any(n => n.IsBlocking))
        {
            notChecked.Add(new JobNotCheckedRollupDto(string.Empty, "ReconcileFailed",
                string.IsNullOrWhiteSpace(reconcile.FailedStep)
                    ? "the rollup reconcile did not finish"
                    : reconcile.FailedStep, true));
        }

        dto.FailedArchives = failed;
        dto.NotCheckedRollups = notChecked;
        dto.Warnings = notificationWarnings;
        var needsAttention = failed.Count > 0 || notChecked.Any(n => n.IsBlocking) || notificationWarnings.Count > 0;
        dto.Outcome = needsAttention ? "SucceededWithWarnings" : "Succeeded";
        if (notificationWarnings.Count > 0)
        {
            var warnings = string.Join(" ", notificationWarnings);
            dto.Reason = string.IsNullOrWhiteSpace(dto.Reason) ? warnings : dto.Reason + " " + warnings;
        }
    }

    private sealed class RestoreResultShape
    {
        public int? BackupFormatVersion { get; set; }

        public List<ArchiveShape>? Archives { get; set; }

        public ReconcileShape? RollupReconcile { get; set; }

        public List<string>? NotificationWarnings { get; set; }
    }

    private sealed class ArchiveShape
    {
        public string? RtId { get; set; }

        public string? Outcome { get; set; }

        public string? Detail { get; set; }
    }

    private sealed class ReconcileShape
    {
        public bool Ok { get; set; }

        public string? FailedStep { get; set; }

        public List<FailedShape>? FailedArchives { get; set; }

        public List<NotCheckedShape>? NotCheckedRollups { get; set; }
    }

    private sealed class FailedShape
    {
        public string? ArchiveRtId { get; set; }

        public string? Reason { get; set; }
    }

    private sealed class NotCheckedShape
    {
        public string? RollupRtId { get; set; }

        public string? Cause { get; set; }

        public string? Reason { get; set; }

        public bool IsBlocking { get; set; }
    }
}
