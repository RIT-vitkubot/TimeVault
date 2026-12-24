using TimeVault.Core.Config;
using TimeVault.Core.Engine;
using TimeVault.Core.Ipc;

namespace TimeVault.Tray.Services;

/// <summary>Realistic built-in data so the UI can be rendered without a service (--screenshots, --demo).</summary>
public sealed class DemoServiceApi : IServiceApi
{
    public bool IsDemo => true;

    private const long GB = 1024L * 1024 * 1024, MB = 1024L * 1024;
    private readonly AppConfig _config;
    private readonly StatusInfo _status;
    private readonly List<RunRecord> _history;
    private readonly DateTime _now = DateTime.UtcNow;

    public DemoServiceApi()
    {
        var nas = new BackupTarget { Id = "t-nas", Name = "NAS Synology", Kind = TargetKind.Folder, Path = @"\\NAS\zalohy", UserName = "vitek", ProtectedPassword = "***", AlternateAddresses = { @"\\10.8.0.2\zalohy" } };
        var usb = new BackupTarget { Id = "t-usb", Name = "USB disk WD Passport", Kind = TargetKind.ExternalDrive, Path = "TimeVault", VolumeId = @"\\?\Volume{6f1c2a10-8d1e-4b51-9a7e-1c2d3e4f5a6b}\", VolumeLabel = "WD Passport" };
        var s3 = new BackupTarget { Id = "t-b2", Name = "Backblaze B2", Kind = TargetKind.S3, Endpoint = "s3.eu-central-003.backblazeb2.com", Region = "eu-central-003", Bucket = "vitek-zalohy", Path = "timevault", UserName = "003a9f0c1e2d", ProtectedPassword = "***", BandwidthLimitKBps = 4096 };
        var gd = new BackupTarget { Id = "t-gd", Name = "Google Disk", Kind = TargetKind.Rclone, RcloneRemote = "gdrive", Path = "Zálohy/TimeVault" };
        var vps = new BackupTarget { Id = "t-vps", Name = "VPS Hetzner", Kind = TargetKind.Sftp, Host = "vps.parma.cz", Port = 22, UserName = "backup", ProtectedPrivateKey = "***", Path = "/srv/backup" };

        var docs = new BackupJob
        {
            Id = "j-docs", Name = "Dokumenty", SourcePath = @"C:\Users\Vitek\Documents", Mode = BackupMode.Timeline,
            TargetIds = { nas.Id, usb.Id },
            Retention = new RetentionPolicy { KeepLast = 10, KeepDaily = 14, KeepWeekly = 8, KeepMonthly = 12, KeepYearly = 3 },
            Schedule = new ScheduleSettings { Kind = ScheduleKind.Interval, IntervalMinutes = 60 },
            Conditions = new RunConditions { MinIdleMinutes = 0, SkipOnMeteredNetwork = true, BlockingProcesses = { "Fusion360" } },
            Excludes = { "node_modules", "*.iso" }, MaxFileSizeMB = 4096,
        };
        var photos = new BackupJob
        {
            Id = "j-photos", Name = "Fotky", SourcePath = @"D:\Fotky", Mode = BackupMode.Mirror, TargetIds = { nas.Id },
            MirrorDeleteMode = MirrorDeleteMode.Archive, MirrorArchiveDays = 30,
            Schedule = new ScheduleSettings { Kind = ScheduleKind.Daily, TimeOfDay = "21:00" },
        };
        var fusion = new BackupJob
        {
            Id = "j-fusion", Name = "Projekty Fusion", SourcePath = @"C:\Users\Vitek\Projekty\Fusion", Mode = BackupMode.Timeline,
            TargetIds = { s3.Id }, Encryption = new EncryptionSettings { Enabled = true, ProtectedPassword = "***" },
            Retention = new RetentionPolicy { KeepLast = 30 },
            Schedule = new ScheduleSettings { Kind = ScheduleKind.Weekly, TimeOfDay = "19:30", Days = new() { DayOfWeek.Monday, DayOfWeek.Wednesday, DayOfWeek.Friday } },
            Conditions = new RunConditions { OnlyOnAcPower = true, UseTimeWindow = true, WindowFrom = "18:00", WindowTo = "23:59" },
            PreCommand = @"C:\Tools\export-fusion.cmd",
        };

        _config = new AppConfig
        {
            General = new GeneralSettings { StaleWarningDays = 3, RetryAfterFailureMinutes = 30, CheckForUpdates = true },
            Targets = { nas, usb, s3, gd, vps },
            Jobs = { docs, photos, fusion },
        };

        var n = _now;
        _status = new StatusInfo
        {
            Version = "2.5.0",
            ServiceStartedUtc = n.AddDays(-2).AddHours(-3),
            TargetsOnline = new() { [nas.Id] = true, [usb.Id] = true, [s3.Id] = true, [gd.Id] = false, [vps.Id] = true },
            Jobs =
            {
                new JobState
                {
                    JobId = docs.Id, Running = true, Progress = 0.42, CurrentTargetId = usb.Id, BytesPerSecond = 38.6 * MB,
                    CurrentItem = @"Škola\Diplomová práce\kapitola-3-mereni.docx",
                    LastAttemptUtc = n.AddHours(-1).AddMinutes(-4), LastSuccessUtc = n.AddHours(-1).AddMinutes(-3), LastResult = RunResult.Success,
                    LastMessage = "12 změněných souborů, zapsáno 84 MB", NextRunUtc = n.AddMinutes(56),
                    Targets =
                    {
                        new TargetRunState { TargetId = nas.Id, LastSuccessUtc = n.AddHours(-1).AddMinutes(-3), LastResult = RunResult.Success, SourceBytes = 48 * GB + 300 * MB, SourceFiles = 18412, StoredBytes = 31 * GB + 512 * MB, SnapshotCount = 64, TargetFreeBytes = 2900 * GB, TargetTotalBytes = 3700 * GB, LastVerifyUtc = n.AddDays(-3), LastVerifyResult = RunResult.Success },
                        new TargetRunState { TargetId = usb.Id, LastSuccessUtc = n.AddDays(-1).AddHours(-2), LastResult = RunResult.Success, SourceBytes = 48 * GB, SourceFiles = 18388, StoredBytes = 29 * GB + 800 * MB, SnapshotCount = 38, TargetFreeBytes = 610 * GB, TargetTotalBytes = 931 * GB },
                    },
                },
                new JobState
                {
                    JobId = photos.Id, LastAttemptUtc = n.AddHours(-17), LastSuccessUtc = n.AddHours(-17), LastResult = RunResult.Success,
                    LastMessage = "Zrcadlo aktuální, 214 nových fotek", NextRunUtc = NextAt(21, 0),
                    Targets = { new TargetRunState { TargetId = nas.Id, LastSuccessUtc = n.AddHours(-17), LastResult = RunResult.Success, SourceBytes = 412 * GB, SourceFiles = 61234, StoredBytes = 412 * GB, SnapshotCount = 1, TargetFreeBytes = 2900 * GB, TargetTotalBytes = 3700 * GB } },
                },
                new JobState
                {
                    JobId = fusion.Id, LastAttemptUtc = n.AddDays(-1).AddHours(-3), LastSuccessUtc = n.AddDays(-4).AddHours(-2), LastResult = RunResult.Warning,
                    LastMessage = "3 soubory byly zamčené a nešlo je přečíst", NextRunUtc = NextAt(19, 30).AddDays(1),
                    WaitingReason = null,
                    Targets = { new TargetRunState { TargetId = s3.Id, LastSuccessUtc = n.AddDays(-4).AddHours(-2), LastResult = RunResult.Warning, LastMessage = "3 soubory byly zamčené", SourceBytes = 23 * GB + 700 * MB, SourceFiles = 2140, StoredBytes = 9 * GB + 200 * MB, SnapshotCount = 41, LastVerifyUtc = n.AddDays(-9), LastVerifyResult = RunResult.Success } },
                },
            },
            Events =
            {
                new ServiceEvent { Seq = 1, TimeUtc = n.AddDays(-1).AddHours(-3), JobId = fusion.Id, Title = "Projekty Fusion – dokončeno s varováním", Message = "3 soubory byly zamčené a nešlo je přečíst", Result = RunResult.Warning },
                new ServiceEvent { Seq = 2, TimeUtc = n.AddHours(-17), JobId = photos.Id, Title = "Fotky – záloha dokončena", Message = "214 nových souborů, 3,1 GB", Result = RunResult.Success },
                new ServiceEvent { Seq = 3, TimeUtc = n.AddHours(-9), JobId = docs.Id, Title = "Dokumenty – kontrola dat v pořádku", Message = "Ověřeno 5 % dat na NAS Synology", Result = RunResult.Success },
                new ServiceEvent { Seq = 4, TimeUtc = n.AddHours(-1).AddMinutes(-3), JobId = docs.Id, Title = "Dokumenty – záloha dokončena", Message = "12 změněných souborů, zapsáno 84 MB", Result = RunResult.Success },
                new ServiceEvent { Seq = 5, TimeUtc = n.AddMinutes(-3), JobId = docs.Id, Title = "Dokumenty – záloha spuštěna", Message = "Ručně z ikony v oznamovací oblasti", Result = RunResult.None },
            },
        };

        _history = BuildHistory();
    }

    private DateTime NextAt(int h, int m)
    {
        var local = DateTime.Now.Date.AddHours(h).AddMinutes(m);
        if (local < DateTime.Now) local = local.AddDays(1);
        return local.ToUniversalTime();
    }

    private List<RunRecord> BuildHistory()
    {
        var rnd = new Random(7);
        var list = new List<RunRecord>();
        long docsStored = 26 * GB, fusionStored = 7 * GB;
        for (int d = 29; d >= 0; d--)
        {
            var day = DateTime.Now.Date.AddDays(-d);
            // Dokumenty: several runs per day
            int runs = d % 7 == 6 ? 1 : 3 + rnd.Next(3);
            for (int r = 0; r < runs; r++)
            {
                var start = day.AddHours(8 + r * 3 + rnd.Next(2)).AddMinutes(rnd.Next(50)).ToUniversalTime();
                if (start > _now.AddMinutes(-10)) continue;
                long written = (long)(rnd.NextDouble() * (d is 12 or 13 ? 900 : 140) * MB) + 2 * MB;
                docsStored += written;
                list.Add(new RunRecord { StartedUtc = start, DurationSeconds = 20 + rnd.Next(160), Kind = RunKind.Backup, JobId = "j-docs", JobName = "Dokumenty", TargetId = "t-nas", Result = RunResult.Success, Message = "Záloha dokončena", Added = rnd.Next(12), Modified = rnd.Next(30), Deleted = rnd.Next(3), SourceBytes = 48 * GB, WrittenBytes = written, StoredBytes = docsStored, SnapshotId = $"20261{d:00}{r}" });
            }
            // Fotky: daily mirror
            if (d > 0)
            {
                long w = (long)(rnd.NextDouble() * (d % 6 == 0 ? 4200 : 600) * MB);
                list.Add(new RunRecord { StartedUtc = day.AddHours(21).ToUniversalTime(), DurationSeconds = 300 + rnd.Next(900), Kind = RunKind.Backup, JobId = "j-photos", JobName = "Fotky", TargetId = "t-nas", Result = d == 18 ? RunResult.Failed : RunResult.Success, Message = d == 18 ? "NAS nebyl dostupný (\\\\NAS\\zalohy)" : "Zrcadlo aktualizováno", Added = rnd.Next(200), Modified = rnd.Next(10), SourceBytes = 412 * GB, WrittenBytes = d == 18 ? 0 : w, StoredBytes = 412 * GB });
            }
            // Projekty Fusion: Mon/Wed/Fri
            if (day.DayOfWeek is DayOfWeek.Monday or DayOfWeek.Wednesday or DayOfWeek.Friday && d > 0)
            {
                long w = (long)(rnd.NextDouble() * 700 * MB) + 40 * MB;
                fusionStored += w;
                var res = d <= 4 ? RunResult.Warning : RunResult.Success;
                list.Add(new RunRecord { StartedUtc = day.AddHours(19).AddMinutes(30).ToUniversalTime(), DurationSeconds = 600 + rnd.Next(1200), Kind = RunKind.Backup, JobId = "j-fusion", JobName = "Projekty Fusion", TargetId = "t-b2", Result = res, Message = res == RunResult.Warning ? "3 soubory byly zamčené a nešlo je přečíst" : "Záloha dokončena", Added = rnd.Next(8), Modified = rnd.Next(25), SourceBytes = 23 * GB, WrittenBytes = w, StoredBytes = fusionStored });
            }
            if (d % 7 == 3)
                list.Add(new RunRecord { StartedUtc = day.AddHours(3).ToUniversalTime(), DurationSeconds = 420, Kind = RunKind.Verify, JobId = "j-docs", JobName = "Dokumenty", TargetId = "t-nas", Result = RunResult.Success, Message = "Kontrola dat v pořádku (přečteno 5 %)", StoredBytes = docsStored });
        }
        list.Add(new RunRecord { StartedUtc = _now.AddDays(-6).AddHours(-2), DurationSeconds = 48, Kind = RunKind.Restore, JobId = "j-docs", JobName = "Dokumenty", TargetId = "t-nas", Result = RunResult.Success, Message = "Obnoveno 3 souborů (2,4 MB)" });
        return list.OrderByDescending(r => r.StartedUtc).ToList();
    }

    public Task<StatusInfo> GetStatusAsync() => Task.FromResult(Json.Clone(_status));
    public Task<AppConfig> GetConfigAsync() => Task.FromResult(Json.Clone(_config));
    public Task SaveConfigAsync(AppConfig config) { _config.Targets = Json.Clone(config.Targets); _config.Jobs = Json.Clone(config.Jobs); _config.General = Json.Clone(config.General); return Task.CompletedTask; }
    public Task RunNowAsync(string jobId, string? tag = null) => Task.CompletedTask;
    public Task RunAllAsync() => Task.CompletedTask;
    public Task CancelAsync(string? jobId) => Task.CompletedTask;
    public Task VerifyAsync(string jobId) => Task.CompletedTask;
    public Task SetPauseAsync(DateTime? untilUtc) { _status.PausedUntilUtc = untilUtc; return Task.CompletedTask; }
    public async Task<string> TestTargetAsync(BackupTarget target) { await Task.Delay(400); return "Připojení funguje. Volné místo: 2,8 TB."; }

    public Task<List<SnapshotSummary>> ListSnapshotsAsync(string jobId, string? targetId)
    {
        var job = _config.FindJob(jobId);
        if (job?.Mode == BackupMode.Mirror)
            return Task.FromResult(new List<SnapshotSummary> { new() { Id = Timeline.MirrorSnapshotId, CreatedUtc = _now.AddHours(-17), Tag = "Aktuální stav zrcadla", Stats = new SnapshotStats { FileCount = 61234, TotalBytes = 412 * GB } } });
        var rnd = new Random(jobId.Length);
        var list = new List<SnapshotSummary>();
        var t = _now.AddHours(-1).AddMinutes(-3);
        string?[] tags = { null, null, null, "před aktualizací Windows", null, null, null, null, "odevzdaná verze DP", null, null, null, null, null, null, null, null, "před přeinstalací" };
        for (int i = 0; i < 18; i++)
        {
            list.Add(new SnapshotSummary
            {
                Id = $"s{i:000}",
                CreatedUtc = t,
                Tag = i < tags.Length ? tags[i] : null,
                Stats = i is 2 or 6 or 7
                    ? new SnapshotStats { FileCount = 18412 - i * 7, TotalBytes = 48 * GB - i * 40 * MB, DurationSeconds = 20 } // nothing changed
                    : new SnapshotStats { FileCount = 18412 - i * 7, TotalBytes = 48 * GB - i * 40 * MB, Added = rnd.Next(14), Modified = rnd.Next(1, 40), Deleted = i == 3 ? 87 : rnd.Next(4), StoredBytes = (long)(rnd.NextDouble() * 160 * MB) + 1 * MB, DurationSeconds = 30 + rnd.Next(100) },
            });
            t = i < 5 ? t.AddHours(-3) : i < 12 ? t.AddDays(-1) : t.AddDays(-7);
        }
        return Task.FromResult(list);
    }

    private static readonly Dictionary<string, (string name, bool dir, long size)[]> Tree = new()
    {
        [""] = new[] { ("Faktury", true, 0L), ("Škola", true, 0L), ("Smlouvy", true, 0L), ("Fotky z mobilu", true, 0L), ("rozpočet-2026.xlsx", false, 86 * 1024L), ("poznámky.txt", false, 4 * 1024L), ("životopis.pdf", false, 312 * 1024L) },
        ["Škola"] = new[] { ("Diplomová práce", true, 0L), ("Matematika 2", true, 0L), ("rozvrh-zima.pdf", false, 220 * 1024L) },
        ["Škola/Diplomová práce"] = new[] { ("obrázky", true, 0L), ("kapitola-1-uvod.docx", false, 1_200_000L), ("kapitola-2-teorie.docx", false, 3_400_000L), ("kapitola-3-mereni.docx", false, 5_800_000L), ("zdroje.bib", false, 24_000L) },
        ["Faktury"] = new[] { ("2025", true, 0L), ("2026", true, 0L) },
        ["Smlouvy"] = new[] { ("nájemní smlouva.pdf", false, 1_400_000L), ("pojištění auta.pdf", false, 640_000L) },
    };

    public Task<List<BrowseItem>> BrowseAsync(string jobId, string? targetId, string snapshotId, string? path)
    {
        path = (path ?? "").Trim('/');
        var res = new List<BrowseItem>();
        if (Tree.TryGetValue(path, out var items))
            foreach (var (name, dir, size) in items)
                res.Add(new BrowseItem { Name = name, IsDirectory = dir, Path = path.Length == 0 ? name : path + "/" + name, Size = dir ? 1_000_000_000L / (name.Length + 1) : size, ModifiedUtc = dir ? null : _now.AddDays(-name.Length) });
        else
            res.Add(new BrowseItem { Name = "soubor.pdf", Path = path + "/soubor.pdf", Size = 420_000, ModifiedUtc = _now.AddDays(-3) });
        return Task.FromResult(res);
    }

    public Task<List<BrowseItem>> SearchAsync(string jobId, string? targetId, string snapshotId, string query) =>
        Task.FromResult(new List<BrowseItem>
        {
            new() { Name = "kapitola-3-mereni.docx", Path = "Škola/Diplomová práce/kapitola-3-mereni.docx", Size = 5_800_000, ModifiedUtc = _now.AddHours(-2) },
            new() { Name = "kapitola-2-teorie.docx", Path = "Škola/Diplomová práce/kapitola-2-teorie.docx", Size = 3_400_000, ModifiedUtc = _now.AddDays(-4) },
            new() { Name = "kapitola-1-uvod.docx", Path = "Škola/Diplomová práce/kapitola-1-uvod.docx", Size = 1_200_000, ModifiedUtc = _now.AddDays(-12) },
        });

    public Task<List<FileChange>> ChangesAsync(string jobId, string? targetId, string snapshotId) =>
        Task.FromResult(new List<FileChange>
        {
            new() { Path = "Škola/Diplomová práce/kapitola-3-mereni.docx", Kind = ChangeKind.Modified, Size = 5_800_000, PreviousSize = 5_420_000 },
            new() { Path = "Škola/Diplomová práce/obrázky/graf-teplota.png", Kind = ChangeKind.Added, Size = 412_000 },
            new() { Path = "Škola/Diplomová práce/obrázky/graf-vlhkost.png", Kind = ChangeKind.Added, Size = 398_000 },
            new() { Path = "rozpočet-2026.xlsx", Kind = ChangeKind.Modified, Size = 86_000, PreviousSize = 85_200 },
            new() { Path = "Faktury/2026/faktura-2026-031.pdf", Kind = ChangeKind.Added, Size = 120_000 },
            new() { Path = "poznámky-staré.txt", Kind = ChangeKind.Deleted, Size = 3_000 },
        });

    public Task<List<HistoryHit>> SearchHistoryAsync(string jobId, string? targetId, string query)
    {
        var snaps = ListSnapshotsAsync(jobId, targetId).Result; // newest first
        DateTime At(int i) => snaps[Math.Min(i, snaps.Count - 1)].CreatedUtc;
        string Id(int i) => snaps[Math.Min(i, snaps.Count - 1)].Id;
        return Task.FromResult(new List<HistoryHit>
        {
            new() { Path = "TEST", Name = "TEST", IsDirectory = true, Size = 2_400_000, FirstSeenUtc = At(9), LastSeenUtc = At(4), LastSnapshotId = Id(4), DeletedUtc = At(3), DeletedSnapshotId = Id(3), VersionCount = 6 },
            new() { Path = "Škola/Matematika 2/test-derivace.pdf", Name = "test-derivace.pdf", Size = 840_000, FirstSeenUtc = At(14), LastSeenUtc = At(8), LastSnapshotId = Id(8), DeletedUtc = At(7), DeletedSnapshotId = Id(7), VersionCount = 7, ChangeCount = 1 },
            new() { Path = "Škola/Diplomová práce/test-mereni.xlsx", Name = "test-mereni.xlsx", Size = 120_000, FirstSeenUtc = At(17), LastSeenUtc = At(0), LastSnapshotId = Id(0), ExistsInLatest = true, VersionCount = 18, ChangeCount = 5 },
        });
    }

    public Task<List<FileVersion>> HistoryAsync(string jobId, string? targetId, string path)
    {
        var list = new List<FileVersion>();
        var t = _now.AddHours(-1);
        long size = 5_800_000;
        for (int i = 0; i < 9; i++)
        {
            list.Add(new FileVersion { SnapshotId = $"s{i * 2:000}", SnapshotUtc = t, ModifiedUtc = t.AddMinutes(-25), Size = size, Changed = i != 3 && i != 6 });
            t = t.AddDays(-1).AddHours(-3);
            if (i != 2 && i != 5) size -= 380_000;
        }
        return Task.FromResult(list);
    }

    public Task RestoreAsync(RestoreRequest request) => Task.CompletedTask;
    public Task ChangeRepoPasswordAsync(string jobId, string newPassword) => Task.CompletedTask;
    public Task ReportIdleAsync(double idleSeconds) => Task.CompletedTask;

    public Task<string> GetLogAsync() => Task.FromResult(string.Join(Environment.NewLine, new[]
    {
        $"{DateTime.Now.AddHours(-1):yyyy-MM-dd HH:mm:ss} [INFO] Dokumenty → NAS Synology: záloha dokončena, 12 změn, zapsáno 84 MB (32 s)",
        $"{DateTime.Now.AddHours(-1):yyyy-MM-dd HH:mm:ss} [INFO] Dokumenty → USB disk WD Passport: cíl není připojen, přeskočeno",
        $"{DateTime.Now.AddMinutes(-3):yyyy-MM-dd HH:mm:ss} [INFO] Dokumenty: spuštěno ručně",
        $"{DateTime.Now.AddMinutes(-3):yyyy-MM-dd HH:mm:ss} [INFO] Stínová kopie C:\\ vytvořena",
        $"{DateTime.Now.AddMinutes(-2):yyyy-MM-dd HH:mm:ss} [INFO] Dokumenty → NAS Synology: 18 412 souborů, 48,3 GB",
    }));

    public Task<List<RunRecord>> GetRunHistoryAsync(string? jobId, int limit = 1000) =>
        Task.FromResult(_history.Where(r => jobId == null || r.JobId == jobId).Take(limit).ToList());

    public Task<List<DriveInfoDto>> ListDrivesAsync() => Task.FromResult(new List<DriveInfoDto>
    {
        new() { VolumeId = @"\\?\Volume{6f1c2a10-8d1e-4b51-9a7e-1c2d3e4f5a6b}\", Label = "WD Passport", Letter = "E:", TotalBytes = 931 * GB, FreeBytes = 610 * GB, Removable = true, FileSystem = "NTFS" },
        new() { VolumeId = @"\\?\Volume{0a9b8c7d-1111-2222-3333-444455556666}\", Label = "SANDISK", Letter = "F:", TotalBytes = 58 * GB, FreeBytes = 41 * GB, Removable = true, FileSystem = "exFAT" },
    });

    public Task<List<RcloneProviderInfo>> RcloneProvidersAsync() => Task.FromResult(new List<RcloneProviderInfo>
    {
        new() { Name = "drive", Description = "Google Drive", Prefix = "drive", UsesOAuth = true },
        new() { Name = "onedrive", Description = "Microsoft OneDrive", Prefix = "onedrive", UsesOAuth = true },
        new() { Name = "dropbox", Description = "Dropbox", Prefix = "dropbox", UsesOAuth = true },
        new() { Name = "pcloud", Description = "Pcloud", Prefix = "pcloud", UsesOAuth = true },
        new() { Name = "box", Description = "Box", Prefix = "box", UsesOAuth = true },
        new()
        {
            Name = "mega", Description = "Mega", Prefix = "mega", UsesOAuth = false,
            Options =
            {
                new() { Name = "user", Help = "User name.", Required = true },
                new() { Name = "pass", Help = "Password.", Required = true, IsPassword = true },
                new() { Name = "debug", Help = "Output more debug from Mega.", Advanced = true },
            },
        },
        new()
        {
            Name = "koofr", Description = "Koofr, Digi Storage and other Koofr-compatible storage providers", Prefix = "koofr", UsesOAuth = false,
            Options =
            {
                new() { Name = "user", Help = "Your user name.", Required = true },
                new() { Name = "password", Help = "Your password for rclone (generate one at https://app.koofr.net/app/admin/preferences/password).", Required = true, IsPassword = true },
            },
        },
    });

    public Task RcloneCreateRemoteAsync(RcloneRemoteRequest request) => Task.CompletedTask;
    public Task<List<string>> RcloneListRemotesAsync() => Task.FromResult(new List<string> { "gdrive", "onedrive-skola" });
}
