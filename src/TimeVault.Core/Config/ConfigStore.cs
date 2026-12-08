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
        _current = JsonFile.LoadOrDefault(path, () => new AppConfig());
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
        }
        foreach (var j in c.Jobs)
        {
            if (string.IsNullOrWhiteSpace(j.Id)) j.Id = Ids.New();
            j.Excludes ??= new();
            j.Schedule ??= new();
            j.Schedule.Days ??= new();
            j.Conditions ??= new();
            j.Conditions.BlockingProcesses ??= new();
            if (j.KeepSnapshots < 1) j.KeepSnapshots = 1;
            if (j.KeepDays < 0) j.KeepDays = 0;
            if (j.Schedule.IntervalMinutes < 1) j.Schedule.IntervalMinutes = 1;
        }
        if (c.General.RetryAfterFailureMinutes < 1) c.General.RetryAfterFailureMinutes = 1;
    }
}
