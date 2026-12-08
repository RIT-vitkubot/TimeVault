using System.Globalization;
using System.Runtime.InteropServices;
using TimeVault.Core.Config;
using TimeVault.Core.Engine;

namespace TimeVault.Tray.Services;

/// <summary>Czech formatting helpers.</summary>
public static class Fmt
{
    public static readonly CultureInfo Cs = CultureInfo.GetCultureInfo("cs-CZ");

    public static string Bytes(long? b) => b is { } v ? Format.Bytes(Math.Max(0, v)) : "–";

    public static string Speed(double? bps) => bps is > 0 ? Format.Bytes((long)bps.Value) + "/s" : "";

    /// <summary>d. M. yyyy H:mm, or "dnes H:mm" / "včera H:mm".</summary>
    public static string When(DateTime? utc)
    {
        if (utc is not { } u || u == default) return "nikdy";
        var l = u.Kind == DateTimeKind.Local ? u : DateTime.SpecifyKind(u, DateTimeKind.Utc).ToLocalTime();
        var today = DateTime.Now.Date;
        if (l.Date == today) return "dnes " + l.ToString("H:mm", Cs);
        if (l.Date == today.AddDays(-1)) return "včera " + l.ToString("H:mm", Cs);
        if (l.Date == today.AddDays(1)) return "zítra " + l.ToString("H:mm", Cs);
        return l.ToString("d. M. yyyy H:mm", Cs);
    }

    public static string Full(DateTime? utc) =>
        utc is { } u && u != default ? DateTime.SpecifyKind(u, DateTimeKind.Utc).ToLocalTime().ToString("d. M. yyyy H:mm", Cs) : "–";

    public static string Ago(DateTime? utc)
    {
        if (utc is not { } u || u == default) return "nikdy";
        var d = DateTime.UtcNow - u;
        if (d.TotalMinutes < 1) return "právě teď";
        if (d.TotalMinutes < 60) return $"před {(int)d.TotalMinutes} min";
        if (d.TotalHours < 24) return $"před {(int)d.TotalHours} h";
        var days = (int)d.TotalDays;
        return days == 1 ? "včera" : $"před {days} {Plural(days, "dnem", "dny", "dny")}";
    }

    public static string Plural(long n, string one, string few, string many) =>
        n == 1 ? one : n is >= 2 and <= 4 ? few : many;

    public static string Count(long n, string one, string few, string many) => $"{n.ToString("N0", Cs)} {Plural(n, one, few, many)}";

    public static string Files(long n) => Count(n, "soubor", "soubory", "souborů");

    public static string PauseText(DateTime? untilUtc) =>
        untilUtc is not { } u ? "" : u >= DateTime.MaxValue.AddDays(-1) ? "Pozastaveno do odvolání" : "Pozastaveno do " + When(u);

    public static string Result(RunResult r) => r switch
    {
        RunResult.Success => "Úspěch",
        RunResult.NoChanges => "Beze změn",
        RunResult.Warning => "Varování",
        RunResult.Failed => "Chyba",
        RunResult.Cancelled => "Zrušeno",
        _ => "Zatím neběželo",
    };

    public static string Kind(RunKind k) => k switch
    {
        RunKind.Backup => "Záloha",
        RunKind.Verify => "Kontrola dat",
        RunKind.Restore => "Obnova",
        _ => k.ToString(),
    };

    public static string TargetKindName(TargetKind k) => k switch
    {
        TargetKind.Folder => "Složka / síťový disk",
        TargetKind.ExternalDrive => "Externí disk",
        TargetKind.Sftp => "SFTP server",
        TargetKind.S3 => "S3 úložiště",
        TargetKind.WebDav => "WebDAV",
        TargetKind.Rclone => "Cloud (rclone)",
        _ => k.ToString(),
    };

    private static readonly string[] DayShort = { "Ne", "Po", "Út", "St", "Čt", "Pá", "So" };

    public static string Schedule(ScheduleSettings s) => s.Kind switch
    {
        ScheduleKind.Manual => "Jen ručně",
        ScheduleKind.Interval => s.IntervalMinutes % 60 == 0 && s.IntervalMinutes >= 60
            ? (s.IntervalMinutes == 60 ? "Každou hodinu" : $"Každých {s.IntervalMinutes / 60} h")
            : $"Každých {s.IntervalMinutes} min",
        ScheduleKind.Daily => $"Denně v {s.TimeOfDay}",
        ScheduleKind.Weekly => (s.Days.Count == 7 ? "Denně" : string.Join(", ", s.Days.OrderBy(d => ((int)d + 6) % 7).Select(d => DayShort[(int)d]))) + $" v {s.TimeOfDay}",
        ScheduleKind.OnTargetConnected => "Po připojení cíle",
        _ => "",
    };

    public static string Mode(BackupJob j) => j.Mode == BackupMode.Timeline ? "Časová linka" : "Zrcadlo";
}

public static class IdleTime
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    public static TimeSpan Get()
    {
        try
        {
            var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
            if (!GetLastInputInfo(ref info)) return TimeSpan.Zero;
            return TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.dwTime));
        }
        catch { return TimeSpan.Zero; }
    }
}
