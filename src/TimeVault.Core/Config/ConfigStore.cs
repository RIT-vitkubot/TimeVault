using System.Text.Json;
using System.Text.Json.Serialization;

namespace TimeVault.Core.Config;

public static class Json
{
    public static readonly JsonSerializerOptions Options = Create(indented: true);
    public static readonly JsonSerializerOptions Compact = Create(indented: false);

    private static JsonSerializerOptions Create(bool indented)
    {
        var o = new JsonSerializerOptions
        {
            WriteIndented = indented,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };
        o.Converters.Add(new JsonStringEnumConverter());
        return o;
    }

    public static T Clone<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, Compact), Compact)!;
}

/// <summary>Atomic JSON file load/save.</summary>
public static class JsonFile
{
    public static T LoadOrDefault<T>(string path, Func<T> fallback)
    {
        try
        {
            if (!File.Exists(path)) return fallback();
            using var fs = File.OpenRead(path);
            return JsonSerializer.Deserialize<T>(fs, Json.Options) ?? fallback();
        }
        catch (JsonException)
        {
            // Keep the broken file for inspection, start from defaults.
            try { File.Copy(path, path + ".broken", overwrite: true); } catch { }
            return fallback();
        }
    }

    public static void Save<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(fs, value, Json.Options);
            fs.Flush(true);
        }
        File.Move(tmp, path, overwrite: true);
    }
}

public sealed class ConfigStore
{
    private readonly object _gate = new();
    public string Path { get; }
    private AppConfig _current;

    public ConfigStore(string path)
    {
        Path = path;
        // damaged file (power loss) → last good copy; a missing file means a fresh start
        _current = JsonFile.LoadOrDefault(path, () => File.Exists(path) ? JsonFile.LoadOrDefault(path + ".bak", () => new AppConfig()) : new AppConfig());
        Normalize(_current);
    }

    public event Action<AppConfig>? Changed;

    /// <summary>A private copy – safe to read while the config changes.</summary>
    public AppConfig Snapshot() { lock (_gate) return Json.Clone(_current); }

    public void Save(AppConfig config)
    {
        Normalize(config);
        lock (_gate)
        {
            JsonFile.Save(Path, config);
            try { JsonFile.Save(Path + ".bak", config); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            _current = Json.Clone(config);
        }
        Changed?.Invoke(Snapshot());
    }

    public static void Normalize(AppConfig c)
    {
        c.Targets ??= new();
        c.Jobs ??= new();
        c.General ??= new();
        foreach (var t in c.Targets)
        {
            if (string.IsNullOrWhiteSpace(t.Id)) t.Id = Ids.New();
            t.NewPassword = null;
            t.NewPrivateKey = null;
            t.Path ??= "";
            t.AlternateAddresses = (t.AlternateAddresses ?? new()).Select(a => a?.Trim() ?? "").Where(a => a.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (t.BandwidthLimitKBps < 0) t.BandwidthLimitKBps = 0;
        }
        foreach (var j in c.Jobs)
        {
            if (string.IsNullOrWhiteSpace(j.Id)) j.Id = Ids.New();
            j.Excludes ??= new();
            j.Schedule ??= new();
            j.Schedule.Days ??= new();
            j.Conditions ??= new();
            j.Conditions.BlockingProcesses ??= new();
            j.Retention ??= new();
            j.Encryption ??= new();
            j.Encryption.NewPassword = null;
            j.TargetIds ??= new();

            // ---- v1 → v2 migration ----
            if (!string.IsNullOrEmpty(j.TargetId))
            {
                if (!j.TargetIds.Contains(j.TargetId)) j.TargetIds.Insert(0, j.TargetId);
                j.TargetId = null;
            }
            if (j.KeepSnapshots is int ks) { j.Retention.KeepLast = ks; j.KeepSnapshots = null; }
            if (j.KeepDays is int kd) { j.Retention.MaxAgeDays = kd; j.KeepDays = null; }
            if (j.MirrorDeletes is bool md) { j.MirrorDeleteMode = md ? MirrorDeleteMode.Delete : MirrorDeleteMode.Keep; j.MirrorDeletes = null; }

            j.TargetIds = j.TargetIds.Where(id => c.Targets.Any(t => t.Id == id)).Distinct().ToList();
            if (j.Retention.KeepLast < 1) j.Retention.KeepLast = 1;
            if (j.Retention.MaxAgeDays < 0) j.Retention.MaxAgeDays = 0;
            if (j.Schedule.IntervalMinutes < 1) j.Schedule.IntervalMinutes = 1;
            j.VerifyReadPercent = Math.Clamp(j.VerifyReadPercent, 0, 100);
            if (j.VerifyEveryDays < 0) j.VerifyEveryDays = 0;
            if (j.MaxFileSizeMB < 0) j.MaxFileSizeMB = 0;
            if (j.FullCheckEveryDays < 0) j.FullCheckEveryDays = 0;
        }
        c.Version = 2;
        if (c.General.RetryAfterFailureMinutes < 1) c.General.RetryAfterFailureMinutes = 1;
    }
}
