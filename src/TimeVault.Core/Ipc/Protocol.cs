using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using TimeVault.Core.Config;
using TimeVault.Core.Engine;

namespace TimeVault.Core.Ipc;

/// <summary>
/// Tray ⇄ service protocol: one JSON line request, one JSON line response per connection over a named pipe.
/// </summary>
public static class Commands
{
    public const string GetStatus = "getStatus";
    public const string GetConfig = "getConfig";
    public const string SaveConfig = "saveConfig";
    public const string RunNow = "runNow";
    public const string RunAll = "runAll";
    public const string Cancel = "cancel";
    public const string TestTarget = "testTarget";
    public const string ListSnapshots = "listSnapshots";
    public const string Browse = "browse";
    public const string Changes = "changes";
    public const string History = "history";
    public const string Restore = "restore";
    public const string ReportIdle = "reportIdle";
    public const string GetLog = "getLog";
}

public sealed class IpcRequest
{
    public string Command { get; set; } = "";
    public JsonElement? Payload { get; set; }
}

public sealed class IpcResponse
{
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public JsonElement? Payload { get; set; }

    public static IpcResponse Success(object? payload = null) => new()
    {
        Ok = true,
        Payload = payload == null ? null : JsonSerializer.SerializeToElement(payload, payload.GetType(), Json.Compact),
    };
    public static IpcResponse Fail(string error) => new() { Ok = false, Error = error };
}

// ---------- payloads ----------

public sealed class JobRef { public string JobId { get; set; } = ""; }
public sealed class SnapshotRef { public string JobId { get; set; } = ""; public string SnapshotId { get; set; } = ""; public string? Path { get; set; } }
public sealed class IdleReport { public double IdleSeconds { get; set; } }
public sealed class TargetTestRequest { public BackupTarget Target { get; set; } = new(); }

public sealed class ServiceEvent
{
    public long Seq { get; set; }
    public DateTime TimeUtc { get; set; }
    public string JobId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Message { get; set; } = "";
    public RunResult Result { get; set; }
}

public sealed class StatusInfo
{
    public string Version { get; set; } = "";
    public DateTime ServiceStartedUtc { get; set; }
    public List<JobState> Jobs { get; set; } = new();
    public List<ServiceEvent> Events { get; set; } = new();
    /// <summary>Running restore, if any.</summary>
    public string? Operation { get; set; }
    public double OperationProgress { get; set; }
}

public sealed class PipeClient
{
    public const string PipeName = "TimeVault.Service.v1";
    private readonly int _timeoutMs;
    public PipeClient(int timeoutMs = 3000) => _timeoutMs = timeoutMs;

    public async Task<T?> CallAsync<T>(string command, object? payload = null, CancellationToken ct = default)
    {
        var resp = await SendAsync(command, payload, ct).ConfigureAwait(false);
        if (!resp.Ok) throw new IpcException(resp.Error ?? "Neznámá chyba služby.");
        return resp.Payload is JsonElement e && e.ValueKind != JsonValueKind.Null ? e.Deserialize<T>(Json.Compact) : default;
    }

    public async Task CallAsync(string command, object? payload = null, CancellationToken ct = default)
    {
        var resp = await SendAsync(command, payload, ct).ConfigureAwait(false);
        if (!resp.Ok) throw new IpcException(resp.Error ?? "Neznámá chyba služby.");
    }

    public async Task<IpcResponse> SendAsync(string command, object? payload, CancellationToken ct)
    {
        using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try { await pipe.ConnectAsync(_timeoutMs, ct).ConfigureAwait(false); }
        catch (TimeoutException) { throw new IpcException("Služba TimeVault neběží (nelze se připojit)."); }

        var req = new IpcRequest { Command = command, Payload = payload == null ? null : JsonSerializer.SerializeToElement(payload, payload.GetType(), Json.Compact) };
        var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
        await writer.WriteLineAsync(JsonSerializer.Serialize(req, Json.Compact).AsMemory(), ct).ConfigureAwait(false);
        var reader = new StreamReader(pipe, Encoding.UTF8);
        var line = await reader.ReadLineAsync(ct).ConfigureAwait(false) ?? throw new IpcException("Služba ukončila spojení.");
        return JsonSerializer.Deserialize<IpcResponse>(line, Json.Compact) ?? throw new IpcException("Neplatná odpověď služby.");
    }
}

public sealed class IpcException(string message) : Exception(message);

/// <summary>Accept loop. The stream factory lets the Windows service apply a pipe ACL.</summary>
public sealed class PipeServer
{
    private readonly Func<NamedPipeServerStream> _factory;
    private readonly Func<IpcRequest, CancellationToken, Task<IpcResponse>> _handler;
    private readonly Action<string>? _log;

    public PipeServer(Func<NamedPipeServerStream> factory, Func<IpcRequest, CancellationToken, Task<IpcResponse>> handler, Action<string>? log = null)
    {
        _factory = factory; _handler = handler; _log = log;
    }

    public static NamedPipeServerStream DefaultFactory() =>
        new(PipeClient.PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = _factory();
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                var p = pipe; pipe = null;
                _ = Task.Run(() => HandleAsync(p, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _log?.Invoke("Chyba IPC: " + ex.Message);
                pipe?.Dispose();
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        await using (pipe)
        {
            try
            {
                var reader = new StreamReader(pipe, Encoding.UTF8);
                var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line == null) return;
                IpcResponse resp;
                try
                {
                    var req = JsonSerializer.Deserialize<IpcRequest>(line, Json.Compact) ?? throw new InvalidDataException("Prázdný požadavek");
                    resp = await _handler(req, ct).ConfigureAwait(false);
                }
                catch (Exception ex) { resp = IpcResponse.Fail(ex.Message); }
                await writer.WriteLineAsync(JsonSerializer.Serialize(resp, Json.Compact).AsMemory(), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        }
    }
}

public static class PayloadExtensions
{
    public static T Get<T>(this IpcRequest r) =>
        r.Payload is JsonElement e && e.ValueKind != JsonValueKind.Null
            ? e.Deserialize<T>(Json.Compact) ?? throw new InvalidDataException("Chybí data požadavku.")
            : throw new InvalidDataException("Chybí data požadavku.");
}
