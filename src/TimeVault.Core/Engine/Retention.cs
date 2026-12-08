using TimeVault.Core.Config;

namespace TimeVault.Core.Engine;

/// <summary>Decides which snapshots survive (restic "forget" semantics).</summary>
public static class Retention
{
    /// <param name="ids">Snapshot ids (time-sortable), any order.</param>
    /// <returns>Ids to delete. The newest snapshot is never deleted.</returns>
    public static List<string> ToDelete(IReadOnlyList<string> ids, RetentionPolicy p, DateTime nowUtc, Func<string, DateTime?>? timeOf = null)
    {
        timeOf ??= SnapshotIds.ParseTime;
        var ordered = ids.Select(id => (Id: id, T: timeOf(id) ?? DateTime.MinValue))
                         .OrderByDescending(x => x.T).ThenByDescending(x => x.Id, StringComparer.Ordinal).ToList();
        if (ordered.Count <= 1) return new();

        var keep = new HashSet<string>(StringComparer.Ordinal) { ordered[0].Id };
        foreach (var s in ordered.Take(Math.Max(1, p.KeepLast))) keep.Add(s.Id);

        void Bucket(int count, Func<DateTime, string> key)
        {
            if (count <= 0) return;
            var seen = new HashSet<string>();
            foreach (var s in ordered) // newest first → first in each bucket is its newest
            {
                var local = s.T.ToLocalTime();
                if (seen.Contains(key(local))) continue;
                if (seen.Count >= count) break;
                seen.Add(key(local));
                keep.Add(s.Id);
            }
        }
        Bucket(p.KeepHourly, t => t.ToString("yyyyMMddHH"));
        Bucket(p.KeepDaily, t => t.ToString("yyyyMMdd"));
        Bucket(p.KeepWeekly, t => $"{System.Globalization.ISOWeek.GetYear(t)}-{System.Globalization.ISOWeek.GetWeekOfYear(t)}");
        Bucket(p.KeepMonthly, t => t.ToString("yyyyMM"));
        Bucket(p.KeepYearly, t => t.ToString("yyyy"));

        if (p.MaxAgeDays > 0)
        {
            var limit = nowUtc.AddDays(-p.MaxAgeDays);
            foreach (var s in ordered.Skip(1)) if (s.T < limit) keep.Remove(s.Id);
        }
        return ordered.Where(s => !keep.Contains(s.Id)).Select(s => s.Id).ToList();
    }
}

public static class SnapshotIds
{
    public static DateTime? ParseTime(string id)
    {
        if (id.Length >= 15 && DateTime.TryParseExact(id[..15], "yyyyMMdd-HHmmss", null,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var t))
            return t;
        return null;
    }
}
