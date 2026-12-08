using System.Text.Json.Serialization;

namespace TimeVault.Core.Config;

public enum BackupMode
{
    /// <summary>Plain copy of the folder – files stay readable on the target, only the latest state is kept.</summary>
    Mirror,
    /// <summary>Deduplicated snapshots – every backup is a full point in time, but only changed data is stored.</summary>
    Timeline,
}

public enum ScheduleKind { Manual, Interval, Daily, Weekly }

public enum RestoreConflict { KeepBoth, Overwrite, Skip }

public sealed class AppConfig
{
    public int Version { get; set; } = 1;
    public GeneralSettings General { get; set; } = new();
    public List<BackupTarget> Targets { get; set; } = new();
    public List<BackupJob> Jobs { get; set; } = new();

    public BackupTarget? FindTarget(string? id) => Targets.FirstOrDefault(t => t.Id == id);
    public BackupJob? FindJob(string? id) => Jobs.FirstOrDefault(j => j.Id == id);
}

public sealed class GeneralSettings
{
    public bool NotifyOnSuccess { get; set; } = false;
    public bool NotifyOnFailure { get; set; } = true;
    public bool NotifyOnWaiting { get; set; } = false;
    /// <summary>Retry delay after a failed backup.</summary>
    public int RetryAfterFailureMinutes { get; set; } = 30;
}

/// <summary>A place where backups go – typically an SMB share like \\srac\backup.</summary>
public sealed class BackupTarget
{
    public string Id { get; set; } = Ids.New();
    public string Name { get; set; } = "Síťový disk";
    /// <summary>UNC path (\\server\share\folder) or a local path.</summary>
    public string Path { get; set; } = @"\\server\share";
    public string? UserName { get; set; }
    /// <summary>DPAPI (LocalMachine) protected password, base64. Never sent to the UI in clear text.</summary>
    public string? ProtectedPassword { get; set; }
    /// <summary>Only used when the UI sends a new password to the service. Never persisted.</summary>
    public string? NewPassword { get; set; }

    [JsonIgnore] public bool HasPassword => !string.IsNullOrEmpty(ProtectedPassword);
    public override string ToString() => $"{Name} ({Path})";
}

public sealed class BackupJob
{
    public string Id { get; set; } = Ids.New();
    public string Name { get; set; } = "Nová záloha";
    public bool Enabled { get; set; } = true;
    public string SourcePath { get; set; } = "";
    public string? TargetId { get; set; }
    /// <summary>Folder inside the target. Empty = derived from the job name.</summary>
    public string TargetSubfolder { get; set; } = "";
    public BackupMode Mode { get; set; } = BackupMode.Mirror;

    /// <summary>Timeline: how many snapshots to keep (the "x backups back").</summary>
    public int KeepSnapshots { get; set; } = 30;
    /// <summary>Timeline: additionally drop snapshots older than N days (0 = no age limit). The newest snapshot is always kept.</summary>
    public int KeepDays { get; set; } = 0;
    /// <summary>Mirror: delete files on the target that were deleted in the source.</summary>
    public bool MirrorDeletes { get; set; } = false;

    /// <summary>Glob patterns. Without '/' they match any file/folder name (e.g. node_modules, *.tmp); with '/' they match the path relative to the source.</summary>
    public List<string> Excludes { get; set; } = new() { "Thumbs.db", "desktop.ini", "~$*", "*.tmp" };

    public ScheduleSettings Schedule { get; set; } = new();
    public RunConditions Conditions { get; set; } = new();

    public string EffectiveSubfolder => string.IsNullOrWhiteSpace(TargetSubfolder) ? Ids.SafeName(Name) : TargetSubfolder.Trim();
}

public sealed class ScheduleSettings
{
    public ScheduleKind Kind { get; set; } = ScheduleKind.Daily;
    public int IntervalMinutes { get; set; } = 60;
    /// <summary>HH:mm, local time (Daily/Weekly).</summary>
    public string TimeOfDay { get; set; } = "20:00";
    public List<DayOfWeek> Days { get; set; } = new() { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday };
    /// <summary>If the PC was off at the scheduled time, run as soon as possible afterwards.</summary>
    public bool RunMissed { get; set; } = true;
}

/// <summary>Conditions that must hold before a due backup actually starts. If not met, the job waits and is re-checked.</summary>
public sealed class RunConditions
{
    public bool OnlyOnAcPower { get; set; } = false;
    /// <summary>When on battery, require at least this charge (0 = ignore).</summary>
    public int MinBatteryPercent { get; set; } = 0;
    public bool UseTimeWindow { get; set; } = false;
    public string WindowFrom { get; set; } = "22:00";
    public string WindowTo { get; set; } = "06:00";
    /// <summary>Process names (without .exe) – while any is running, the backup waits (games, Fusion 360, ...).</summary>
    public List<string> BlockingProcesses { get; set; } = new();
    /// <summary>Only run when the user has been idle for N minutes (0 = ignore). Reported by the tray app.</summary>
    public int MinIdleMinutes { get; set; } = 0;
    /// <summary>Timeline: don't create a new snapshot when nothing changed.</summary>
    public bool SkipIfNoChanges { get; set; } = true;
}

public static class Ids
{
    public static string New() => Guid.NewGuid().ToString("N")[..12];

    public static string SafeName(string name)
    {
        var invalid = System.IO.Path.GetInvalidFileNameChars().Concat(new[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' }).ToHashSet();
        var s = new string(name.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim('.', ' ');
        return string.IsNullOrEmpty(s) ? "zaloha" : s;
    }
}
