namespace HomeFileBackup.Core;

public sealed record BackupScheduleDecision(BackupKind? Kind, string Reason);

/// <summary>Chooses the next scheduled run from verified, complete restore points.</summary>
public static class BackupSchedulePlanner
{
    public static BackupScheduleDecision ChooseNext(
        IReadOnlyList<BackupManifest> runs,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(runs);
        var localNow = now.LocalDateTime;
        var today = DateOnly.FromDateTime(localNow);
        var eligibleRuns = runs.Where(run => run.Verified && run.IsComplete).ToArray();
        var latestFull = eligibleRuns
            .Where(run => run.Kind == BackupKind.Full)
            .OrderByDescending(run => run.CreatedUtc)
            .FirstOrDefault();

        if (latestFull is null)
            return new BackupScheduleDecision(BackupKind.Full, "No verified, complete Full run exists.");

        var latestFullDate = DateOnly.FromDateTime(latestFull.CreatedUtc.LocalDateTime);
        if (latestFullDate.Year < today.Year || latestFullDate.Year == today.Year && latestFullDate.Month < today.Month)
            return new BackupScheduleDecision(BackupKind.Full, "A Full run is due for this month.");

        var weekStart = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        if (latestFullDate < weekStart)
        {
            var hasDifferentialThisWeek = eligibleRuns.Any(run =>
                run.Kind == BackupKind.Differential &&
                string.Equals(run.BaseRunId, latestFull.RunId, StringComparison.OrdinalIgnoreCase) &&
                DateOnly.FromDateTime(run.CreatedUtc.LocalDateTime) >= weekStart);
            if (!hasDifferentialThisWeek)
                return new BackupScheduleDecision(BackupKind.Differential,
                    "The current week's Differential is due (including a catch-up after the PC was offline).");
        }

        var hasSuccessfulRunToday = eligibleRuns.Any(run =>
            DateOnly.FromDateTime(run.CreatedUtc.LocalDateTime) == today);
        return hasSuccessfulRunToday
            ? new BackupScheduleDecision(null, "A verified, complete backup already exists for today.")
            : new BackupScheduleDecision(BackupKind.Incremental, "A daily Incremental run is due.");
    }
}
