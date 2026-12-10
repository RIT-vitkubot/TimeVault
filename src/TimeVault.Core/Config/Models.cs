using System.Text.Json.Serialization;

namespace TimeVault.Core.Config;

public enum BackupMode
{
    /// <summary>Plain copy of the folder – files stay readable on the target, only the latest state is kept.</summary>
    Mirror,
    /// <summary>Deduplicated snapshots – every backup is a full point in time, but only changed data is stored.</summary>
    Timeline,
}

public enum ScheduleKind
{
    Manual,
    Interval,
    Daily,
    Weekly,
    /// <summary>Run whenever the target becomes reachable (USB disk plugged in, home network joined), at most once per IntervalMinutes.</summary>
    OnTargetConnected,
}

public enum RestoreConflict { KeepBoth, Overwrite, Skip }

/// <summary>What a mirror does with files deleted in the source.</summary>
public enum MirrorDeleteMode
{
    /// <summary>Leave them on the target.</summary>
    Keep,
    /// <summary>Move them to .timevault/deleted/&lt;date&gt;/ on the target (recoverable, cleaned after N days).</summary>
    Archive,
    /// <summary>Delete them on the target.</summary>
    Delete,
}

public enum TargetKind
{
    /// <summary>Local folder or SMB share (\\server\share\path).</summary>
    Folder,
    /// <summary>External / USB disk recognised by its volume id, whatever drive letter it gets.</summary>
    ExternalDrive,
    Sftp,
    /// <summary>Amazon S3 or compatible (Backblaze B2, MinIO, Wasabi, Cloudflare R2…).</summary>
    S3,
    /// <summary>WebDAV (Nextcloud, ownCloud, Synology, …).</summary>
    WebDav,
    /// <summary>Any of the 70+ providers supported by rclone (Google Drive, OneDrive, Dropbox, …) through an rclone remote.</summary>
    Rclone,
}

public sealed class AppConfig
{
    public int Version { get; set; } = 2;
    public GeneralSettings General { get; set; } = new();
    public List<BackupTarget> Targets { get; set; } = new();
    public List<BackupJob> Jobs { get; set; } = new();

    public BackupTarget? FindTarget(string? id) => Targets.FirstOrDefault(t => t.Id == id);
    public BackupJob? FindJob(string? id) => Jobs.FirstOrDefault(j => j.Id == id);
}

public sealed class GeneralSettings
{
    /// <summary>Retry delay after a failed backup.</summary>
    public int RetryAfterFailureMinutes { get; set; } = 30;
    /// <summary>Highlight (in the UI) a job without a successful backup for this many days. 0 = off.</summary>
    public int StaleWarningDays { get; set; } = 3;
    public bool CheckForUpdates { get; set; } = true;
    /// <summary>UI theme: System, Light, Dark.</summary>
    public string Theme { get; set; } = "System";
}

/// <summary>A place where backups go.</summary>
public sealed class BackupTarget
{
    public string Id { get; set; } = Ids.New();
    public string Name { get; set; } = "Síťový disk";
    public TargetKind Kind { get; set; } = TargetKind.Folder;

    /// <summary>
    /// Folder: UNC or local path. ExternalDrive: folder on the drive (e.g. "TimeVault").
    /// Sftp / WebDav / Rclone: remote folder. S3: key prefix inside the bucket.
    /// </summary>
    public string Path { get; set; } = "";

    /// <summary>SMB / SFTP / WebDAV user name, S3 access key id.</summary>
    public string? UserName { get; set; }
    /// <summary>DPAPI protected secret (SMB/SFTP/WebDAV password, S3 secret key). Never sent to the UI.</summary>
    public string? ProtectedPassword { get; set; }
    /// <summary>Only used when the UI sends a new secret to the service. Never persisted.</summary>
    public string? NewPassword { get; set; }

    // SFTP
    public string? Host { get; set; }
    public int Port { get; set; } = 0;
    /// <summary>DPAPI protected private key (OpenSSH/PEM text).</summary>
    public string? ProtectedPrivateKey { get; set; }
    public string? NewPrivateKey { get; set; }
    /// <summary>Expected SHA-256 host key fingerprint (base64). Filled on first successful connection (trust on first use).</summary>
    public string? HostKeyFingerprint { get; set; }

    // S3
    public string? Endpoint { get; set; }
    public string? Region { get; set; }
    public string? Bucket { get; set; }

    // WebDAV
    public string? Url { get; set; }

    // External drive
    /// <summary>Volume GUID path (\\?\Volume{…}\) of the disk.</summary>
    public string? VolumeId { get; set; }
    public string? VolumeLabel { get; set; }

    // Rclone
    /// <summary>Name of the remote in TimeVault's own rclone.conf (ProgramData\TimeVault\rclone.conf).</summary>
    public string? RcloneRemote { get; set; }

    /// <summary>Upload limit in KB/s (0 = unlimited).</summary>
    public int BandwidthLimitKBps { get; set; } = 0;

    /// <summary>
    /// Backup addresses of the same storage, tried in order when the main one is unreachable
    /// (e.g. the NAS over WireGuard when away from home). Folder: full path (\\10.8.0.2\share\dir);
    /// SFTP: host or host:port; WebDAV: URL; S3: endpoint.
    /// </summary>
    public List<string> AlternateAddresses { get; set; } = new();

    /// <summary>Copy of this target pointing at address <paramref name="index"/> (0 = main, 1.. = alternates).</summary>
    public BackupTarget WithAddress(int index)
    {
        var c = (BackupTarget)MemberwiseClone();
        c.AlternateAddresses = new();
        if (index == 0) return c;
        var a = AlternateAddresses[index - 1].Trim();
        switch (Kind)
        {
            case TargetKind.Folder: c.Path = a; break;
            case TargetKind.WebDav: c.Url = a; break;
            case TargetKind.S3: c.Endpoint = a; break;
            case TargetKind.Sftp:
                var colon = a.LastIndexOf(':');
                if (colon > 0 && !a.Contains(']') && int.TryParse(a[(colon + 1)..], out var port) && a.Count(ch => ch == ':') == 1)
                { c.Host = a[..colon]; c.Port = port; }
                else c.Host = a.Trim('[', ']');
                break;
        }
        return c;
    }

    [JsonIgnore] public bool SupportsAlternates => Kind is TargetKind.Folder or TargetKind.Sftp or TargetKind.WebDav or TargetKind.S3;

    /// <summary>Main address + alternates, as human readable strings.</summary>
    public IEnumerable<string> AllAddresses()
    {
        yield return Kind switch { TargetKind.Sftp => Host ?? "", TargetKind.WebDav => Url ?? "", TargetKind.S3 => Endpoint ?? "AWS", _ => Path };
        if (SupportsAlternates) foreach (var a in AlternateAddresses) yield return a;
    }

    [JsonIgnore] public bool HasPassword => !string.IsNullOrEmpty(ProtectedPassword);
    [JsonIgnore] public bool HasPrivateKey => !string.IsNullOrEmpty(ProtectedPrivateKey);
    [JsonIgnore] public bool IsNetwork => Kind is not (TargetKind.ExternalDrive) && !(Kind == TargetKind.Folder && !Path.StartsWith(@"\\"));

    public string Describe() => Kind switch
    {
        TargetKind.Folder => Path,
        TargetKind.ExternalDrive => $"Externí disk {VolumeLabel ?? VolumeId}" + (string.IsNullOrEmpty(Path) ? "" : $" \\{Path}"),
        TargetKind.Sftp => $"sftp://{UserName}@{Host}{(Port > 0 && Port != 22 ? ":" + Port : "")}/{Path.TrimStart('/')}",
        TargetKind.S3 => $"s3://{Bucket}/{Path.TrimStart('/')}" + (string.IsNullOrEmpty(Endpoint) ? "" : $" ({Endpoint})"),
        TargetKind.WebDav => $"{Url?.TrimEnd('/')}/{Path.TrimStart('/')}",
        TargetKind.Rclone => $"rclone {RcloneRemote}:{Path}",
        _ => Path,
    };

    public override string ToString() => $"{Name} – {Describe()}";
}

/// <summary>restic-style retention: a snapshot survives if any rule keeps it.</summary>
public sealed class RetentionPolicy
{
    /// <summary>Always keep the newest N snapshots (the "x backups back").</summary>
    public int KeepLast { get; set; } = 30;
    /// <summary>Keep the newest snapshot of each of the last N hours / days / weeks / months / years that have a snapshot. 0 = rule off.</summary>
    public int KeepHourly { get; set; }
    public int KeepDaily { get; set; }
    public int KeepWeekly { get; set; }
    public int KeepMonthly { get; set; }
    public int KeepYearly { get; set; }
    /// <summary>Hard limit: delete everything older than N days, except the newest snapshot. 0 = off.</summary>
    public int MaxAgeDays { get; set; }

    [JsonIgnore] public bool IsAdvanced => KeepHourly + KeepDaily + KeepWeekly + KeepMonthly + KeepYearly > 0;
}

public sealed class EncryptionSettings
{
    public bool Enabled { get; set; }
    /// <summary>DPAPI protected repository password.</summary>
    public string? ProtectedPassword { get; set; }
    public string? NewPassword { get; set; }
    [JsonIgnore] public bool HasPassword => !string.IsNullOrEmpty(ProtectedPassword);
}

public sealed class BackupJob
{
    public string Id { get; set; } = Ids.New();
    public string Name { get; set; } = "Nová záloha";
    public bool Enabled { get; set; } = true;
    public string SourcePath { get; set; } = "";

    /// <summary>One or more targets (3-2-1: e.g. NAS + external disk). The job is backed up to each of them.</summary>
    public List<string> TargetIds { get; set; } = new();
    /// <summary>Legacy (v1) single target – migrated into TargetIds.</summary>
    public string? TargetId { get; set; }

    /// <summary>Folder inside the target. Empty = derived from the job name.</summary>
    public string TargetSubfolder { get; set; } = "";
    public BackupMode Mode { get; set; } = BackupMode.Mirror;

    public RetentionPolicy Retention { get; set; } = new();
    /// <summary>Legacy (v1) – migrated into Retention.</summary>
    public int? KeepSnapshots { get; set; }
    /// <summary>Legacy (v1) – migrated into Retention.</summary>
    public int? KeepDays { get; set; }

    public MirrorDeleteMode MirrorDeleteMode { get; set; } = MirrorDeleteMode.Archive;
    /// <summary>Mirror archive: delete archived (deleted) files after N days. 0 = never.</summary>
    public int MirrorArchiveDays { get; set; } = 30;
    /// <summary>Legacy (v1).</summary>
    public bool? MirrorDeletes { get; set; }

    public EncryptionSettings Encryption { get; set; } = new();

    /// <summary>Use a Volume Shadow Copy so open/locked files (Outlook, databases, open CAD files) are backed up consistently. Windows only.</summary>
    public bool UseShadowCopy { get; set; } = true;

    /// <summary>Check the backup data every N days (0 = off).</summary>
    public int VerifyEveryDays { get; set; } = 7;
    /// <summary>Percentage of stored data to re-read and checksum during verification (0 = only check that all data exists).</summary>
    public int VerifyReadPercent { get; set; } = 5;

    /// <summary>
    /// The service keeps a local record of what is on the target so it doesn't have to list it every run.
    /// Every N days the target is checked in full anyway. 0 = always check the target in full (no local record).
    /// </summary>
    public int FullCheckEveryDays { get; set; } = 7;

    /// <summary>Command run before the backup (cmd /c). A non-zero exit code cancels the backup.</summary>
    public string? PreCommand { get; set; }
    /// <summary>Command run after the backup (always). Env vars TIMEVAULT_RESULT and TIMEVAULT_JOB are set.</summary>
    public string? PostCommand { get; set; }

    /// <summary>Glob patterns. Without '/' they match any file/folder name (e.g. node_modules, *.tmp); with '/' they match the path relative to the source.</summary>
    public List<string> Excludes { get; set; } = new() { "Thumbs.db", "desktop.ini", "~$*", "*.tmp", "$RECYCLE.BIN", "System Volume Information" };
    /// <summary>Skip files bigger than this many MB (0 = no limit).</summary>
    public int MaxFileSizeMB { get; set; } = 0;

    public ScheduleSettings Schedule { get; set; } = new();
    public RunConditions Conditions { get; set; } = new();

    public string EffectiveSubfolder => string.IsNullOrWhiteSpace(TargetSubfolder) ? Ids.SafeName(Name) : TargetSubfolder.Trim().Replace('\\', '/').Trim('/');
}

public sealed class ScheduleSettings
{
    public ScheduleKind Kind { get; set; } = ScheduleKind.Daily;
    /// <summary>Interval: every N minutes. OnTargetConnected: at most once per N minutes.</summary>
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
    /// <summary>Don't run on metered connections (mobile hotspot) when a target is on the network.</summary>
    public bool SkipOnMeteredNetwork { get; set; } = true;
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
