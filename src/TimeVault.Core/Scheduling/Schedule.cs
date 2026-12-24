using System.Globalization;
using TimeVault.Core.Config;

namespace TimeVault.Core.Scheduling;

public static class ScheduleCalculator
{
    /// <summary>Grace period: with RunMissed=false a slot is still taken if we are at most this late.</summary>
    public static readonly TimeSpan MissedGrace = TimeSpan.FromMinutes(30);

    /// <summary>
    /// When the job should run next (local time). A value &lt;= now means "due now". Null = never (manual).
    /// </summary>
    public static DateTime? NextDue(BackupJob job, JobState state, DateTime nowLocal, GeneralSettings general)
    {
        var s = job.Schedule;
        DateTime? lastSuccess = state.LastSuccessUtc?.ToLocalTime();
        DateTime? lastAttempt = state.LastAttemptUtc?.ToLocalTime();

        // A run cancelled by the user counts as handled – don't start it again 20 seconds later.
        DateTime? anchor = state.LastCancelUtc?.ToLocalTime() is DateTime lc && (lastSuccess is null || lc > lastSuccess) ? lc : lastSuccess;

        DateTime? due = s.Kind switch
        {
            ScheduleKind.Manual => null,
            ScheduleKind.Interval or ScheduleKind.OnTargetConnected => anchor is null ? nowLocal : anchor.Value.AddMinutes(s.IntervalMinutes),
            ScheduleKind.Daily or ScheduleKind.Weekly => NextSlot(job, anchor, nowLocal),
            _ => null,
        };
        if (due is null) return null;

        // After a failure don't hammer the target – wait the retry delay.
        if (lastAttempt is not null && (lastSuccess is null || lastAttempt > lastSuccess) && state.LastResult is RunResult.Failed)
        {
            var retry = lastAttempt.Value.AddMinutes(general.RetryAfterFailureMinutes);
            if (retry > due) due = retry;
        }
        return due;
    }

    private static DateTime? NextSlot(BackupJob job, DateTime? lastSuccess, DateTime now)
    {
        var s = job.Schedule;
        var time = ParseTime(s.TimeOfDay) ?? new TimeSpan(20, 0, 0);
        var days = s.Kind == ScheduleKind.Daily || s.Days.Count == 0
            ? Enum.GetValues<DayOfWeek>().ToHashSet()
            : s.Days.ToHashSet();

        // Anchor: the last success, or a week ago for a brand new job (so the first backup happens soon).
        var anchor = lastSuccess ?? now.AddDays(-7);
        if (!s.RunMissed)
        {
            var floor = now - MissedGrace;
            if (anchor < floor) anchor = floor;
        }

        for (int i = 0; i <= 8 * 7; i++)
        {
            var day = anchor.Date.AddDays(i);
            if (!days.Contains(day.DayOfWeek)) continue;
            var slot = day + time;
            if (slot > anchor) return slot;
        }
        return null;
    }

    public static TimeSpan? ParseTime(string? hhmm)
    {
        if (string.IsNullOrWhiteSpace(hhmm)) return null;
        if (TimeSpan.TryParseExact(hhmm.Trim(), new[] { @"h\:mm", @"hh\:mm", @"h\:mm\:ss", @"hh\:mm\:ss" }, CultureInfo.InvariantCulture, out var t)
            && t >= TimeSpan.Zero && t < TimeSpan.FromDays(1))
            return t;
        return null;
    }

    public static bool InWindow(string from, string to, DateTime nowLocal)
    {
        var f = ParseTime(from); var t = ParseTime(to);
        if (f is null || t is null || f == t) return true;
        var now = nowLocal.TimeOfDay;
        return f < t ? now >= f && now < t : now >= f || now < t; // overnight window, e.g. 22:00–06:00
    }
}

public sealed record PowerInfo(bool OnAcPower, int? BatteryPercent);

/// <summary>Everything about the machine the conditions need. Implemented with Win32 calls in the service.</summary>
public interface ISystemProbe
{
    PowerInfo GetPower();
    bool IsProcessRunning(string name);
    /// <summary>How long the user has been idle, or null when unknown (nobody logged in / tray not running).</summary>
    TimeSpan? UserIdle { get; }
    /// <summary>True when the active internet connection is metered (mobile hotspot, data cap).</summary>
    bool IsMeteredNetwork();
}

public static class ConditionEvaluator
{
    /// <summary>Returns null when the job may run, otherwise a human readable reason (Czech) why it waits.</summary>
    public static string? WhyNot(BackupJob job, ISystemProbe probe, DateTime nowLocal, bool usesNetworkTarget = false)
    {
        var c = job.Conditions;
        if (usesNetworkTarget && c.SkipOnMeteredNetwork && probe.IsMeteredNetwork())
            return "Čeká – připojení je účtované po datech (mobilní data)";
        if (c.UseTimeWindow && !ScheduleCalculator.InWindow(c.WindowFrom, c.WindowTo, nowLocal))
            return $"Čeká na časové okno {c.WindowFrom}–{c.WindowTo}";

        if (c.OnlyOnAcPower || c.MinBatteryPercent > 0)
        {
            var p = probe.GetPower();
            if (c.OnlyOnAcPower && !p.OnAcPower) return "Čeká na připojení nabíječky";
            if (!p.OnAcPower && c.MinBatteryPercent > 0 && p.BatteryPercent is int b && b < c.MinBatteryPercent)
                return $"Baterie {b} % < {c.MinBatteryPercent} %";
        }

        foreach (var name in c.BlockingProcesses.Select(n => n.Trim()).Where(n => n.Length > 0))
        {
            var clean = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
            if (probe.IsProcessRunning(clean)) return $"Běží {clean} – záloha počká";
        }

        if (c.MinIdleMinutes > 0 && probe.UserIdle is TimeSpan idle && idle < TimeSpan.FromMinutes(c.MinIdleMinutes))
            return $"Čeká, až nebudeš u počítače {c.MinIdleMinutes} min";

        return null;
    }
}
