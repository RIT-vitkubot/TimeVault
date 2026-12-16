using TimeVault.Core.Config;
using TimeVault.Core.Engine;
using TimeVault.Core.Ipc;

namespace TimeVault.Tray.Services;

/// <summary>
/// Everything the UI needs from the TimeVault service. Implemented over the named pipe
/// (<see cref="PipeServiceApi"/>) and by built-in demo data (<see cref="DemoServiceApi"/>, used by --screenshots).
/// All methods throw <see cref="IpcException"/> (or <see cref="TimeoutException"/>) with a human readable Czech message on failure.
/// </summary>
public interface IServiceApi
{
    bool IsDemo { get; }

    Task<StatusInfo> GetStatusAsync();
    Task<AppConfig> GetConfigAsync();
    Task SaveConfigAsync(AppConfig config);

    Task RunNowAsync(string jobId, string? tag = null);
    Task RunAllAsync();
    Task CancelAsync(string? jobId);
    Task VerifyAsync(string jobId);
    /// <summary>null = resume; DateTime.MaxValue = until resumed.</summary>
    Task SetPauseAsync(DateTime? untilUtc);

    Task<string> TestTargetAsync(BackupTarget target);

    Task<List<SnapshotSummary>> ListSnapshotsAsync(string jobId, string? targetId);
    Task<List<BrowseItem>> BrowseAsync(string jobId, string? targetId, string snapshotId, string? path);
    Task<List<BrowseItem>> SearchAsync(string jobId, string? targetId, string snapshotId, string query);
    Task<List<FileChange>> ChangesAsync(string jobId, string? targetId, string snapshotId);
    Task<List<FileVersion>> HistoryAsync(string jobId, string? targetId, string path);
    Task<List<HistoryHit>> SearchHistoryAsync(string jobId, string? targetId, string query);
    Task RestoreAsync(RestoreRequest request);
    Task ChangeRepoPasswordAsync(string jobId, string newPassword);

    Task ReportIdleAsync(double idleSeconds);
    Task<string> GetLogAsync();
    Task<List<RunRecord>> GetRunHistoryAsync(string? jobId, int limit = 1000);

    Task<List<DriveInfoDto>> ListDrivesAsync();
    Task<List<RcloneProviderInfo>> RcloneProvidersAsync();
    Task RcloneCreateRemoteAsync(RcloneRemoteRequest request);
    Task<List<string>> RcloneListRemotesAsync();
}

/// <summary>Talks to TimeVault.Service over the named pipe. One request per connection.</summary>
public sealed class PipeServiceApi : IServiceApi
{
    public bool IsDemo => false;

    private static readonly PipeClient Client = new(3000);

    private static async Task<T> Call<T>(string command, object? payload, int timeoutMs, T fallback)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            var r = await Task.Run(() => Client.CallAsync<T>(command, payload, cts.Token)).ConfigureAwait(false);
            return r ?? fallback;
        }
        catch (OperationCanceledException) { throw new TimeoutException("Služba neodpověděla včas."); }
        catch (IOException ex) { throw new IpcException("Spojení se službou se přerušilo: " + ex.Message); }
        catch (UnauthorizedAccessException) { throw new IpcException("Ke službě TimeVault nemáš přístup."); }
    }

    private static async Task Call(string command, object? payload, int timeoutMs = 15000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        try { await Task.Run(() => Client.CallAsync(command, payload, cts.Token)).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw new TimeoutException("Služba neodpověděla včas."); }
        catch (IOException ex) { throw new IpcException("Spojení se službou se přerušilo: " + ex.Message); }
        catch (UnauthorizedAccessException) { throw new IpcException("Ke službě TimeVault nemáš přístup."); }
    }

    public Task<StatusInfo> GetStatusAsync() => Call(Commands.GetStatus, null, 6000, new StatusInfo());
    public Task<AppConfig> GetConfigAsync() => Call(Commands.GetConfig, null, 10000, new AppConfig());
    public Task SaveConfigAsync(AppConfig config) => Call(Commands.SaveConfig, config, 30000);
    public Task RunNowAsync(string jobId, string? tag = null) => Call(Commands.RunNow, new JobRef { JobId = jobId, Tag = string.IsNullOrWhiteSpace(tag) ? null : tag.Trim() });
    public Task RunAllAsync() => Call(Commands.RunAll, null);
    public Task CancelAsync(string? jobId) => Call(Commands.Cancel, jobId == null ? null : new JobRef { JobId = jobId });
    public Task VerifyAsync(string jobId) => Call(Commands.Verify, new JobRef { JobId = jobId });
    public Task SetPauseAsync(DateTime? untilUtc) => Call(Commands.SetPause, untilUtc == null ? null : new PauseRequest { UntilUtc = untilUtc });
    public Task<string> TestTargetAsync(BackupTarget target) => Call(Commands.TestTarget, new TargetTestRequest { Target = target }, 60000, "");

    public Task<List<SnapshotSummary>> ListSnapshotsAsync(string jobId, string? targetId) =>
        Call(Commands.ListSnapshots, new SnapshotRef { JobId = jobId, TargetId = targetId }, 120000, new List<SnapshotSummary>());
    public Task<List<BrowseItem>> BrowseAsync(string jobId, string? targetId, string snapshotId, string? path) =>
        Call(Commands.Browse, new SnapshotRef { JobId = jobId, TargetId = targetId, SnapshotId = snapshotId, Path = path }, 120000, new List<BrowseItem>());
    public Task<List<BrowseItem>> SearchAsync(string jobId, string? targetId, string snapshotId, string query) =>
        Call(Commands.Search, new SnapshotRef { JobId = jobId, TargetId = targetId, SnapshotId = snapshotId, Query = query }, 120000, new List<BrowseItem>());
    public Task<List<FileChange>> ChangesAsync(string jobId, string? targetId, string snapshotId) =>
        Call(Commands.Changes, new SnapshotRef { JobId = jobId, TargetId = targetId, SnapshotId = snapshotId }, 120000, new List<FileChange>());
    public Task<List<FileVersion>> HistoryAsync(string jobId, string? targetId, string path) =>
        Call(Commands.History, new SnapshotRef { JobId = jobId, TargetId = targetId, Path = path }, 300000, new List<FileVersion>());
    public Task<List<HistoryHit>> SearchHistoryAsync(string jobId, string? targetId, string query) =>
        Call(Commands.SearchHistory, new SnapshotRef { JobId = jobId, TargetId = targetId, Query = query }, 600000, new List<HistoryHit>());
    public Task RestoreAsync(RestoreRequest request) => Call(Commands.Restore, request, 60000);
    public Task ChangeRepoPasswordAsync(string jobId, string newPassword) =>
        Call(Commands.ChangeRepoPassword, new RepoPasswordChange { JobId = jobId, NewPassword = newPassword }, 300000);

    public Task ReportIdleAsync(double idleSeconds) => Call(Commands.ReportIdle, new IdleReport { IdleSeconds = idleSeconds }, 4000);
    public Task<string> GetLogAsync() => Call(Commands.GetLog, null, 15000, "");
    public Task<List<RunRecord>> GetRunHistoryAsync(string? jobId, int limit = 1000) =>
        Call(Commands.GetRunHistory, new HistoryQuery { JobId = jobId, Limit = limit }, 15000, new List<RunRecord>());

    public Task<List<DriveInfoDto>> ListDrivesAsync() => Call(Commands.ListDrives, null, 15000, new List<DriveInfoDto>());
    public Task<List<RcloneProviderInfo>> RcloneProvidersAsync() => Call(Commands.RcloneProviders, null, 30000, new List<RcloneProviderInfo>());
    public Task RcloneCreateRemoteAsync(RcloneRemoteRequest request) => Call(Commands.RcloneCreateRemote, request, 60000);
    public Task<List<string>> RcloneListRemotesAsync() => Call(Commands.RcloneListRemotes, null, 30000, new List<string>());
}

/// <summary>rclone backend as serialised by the service (Storage library record: Name, Description, Prefix, UsesOAuth, Options).</summary>
public sealed class RcloneProviderInfo
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string? Prefix { get; set; }
    public bool UsesOAuth { get; set; }
    public List<RcloneOptionInfo> Options { get; set; } = new();
    public override string ToString() => string.IsNullOrEmpty(Description) ? Name : Description;
}

public sealed class RcloneOptionInfo
{
    public string Name { get; set; } = "";
    public string? Help { get; set; }
    public bool Required { get; set; }
    public bool IsPassword { get; set; }
    public bool Advanced { get; set; }
    public string? Default { get; set; }
    public List<string>? Examples { get; set; }
}
