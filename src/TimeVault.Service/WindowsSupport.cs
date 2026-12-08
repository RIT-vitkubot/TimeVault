using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using TimeVault.Core.Scheduling;

namespace TimeVault.Service;

/// <summary>Simple daily-rotated text log in ProgramData\TimeVault\logs.</summary>
public sealed class FileLog
{
    private readonly string _dir;
    private readonly object _gate = new();
    public FileLog(string dir) { _dir = dir; Directory.CreateDirectory(dir); Cleanup(); }

    private string Current => Path.Combine(_dir, $"timevault-{DateTime.Now:yyyy-MM-dd}.log");

    public void Write(string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}";
        lock (_gate) { try { File.AppendAllText(Current, line, Encoding.UTF8); } catch { } }
    }

    public string Tail(int lines)
    {
        lock (_gate)
        {
            var files = Directory.GetFiles(_dir, "timevault-*.log").OrderByDescending(f => f).Take(2).Reverse();
            var all = files.SelectMany(f => { try { return File.ReadAllLines(f); } catch { return Array.Empty<string>(); } }).ToList();
            return string.Join(Environment.NewLine, all.Skip(Math.Max(0, all.Count - lines)));
        }
    }

    private void Cleanup()
    {
        foreach (var f in Directory.GetFiles(_dir, "timevault-*.log"))
            if (File.GetLastWriteTime(f) < DateTime.Now.AddDays(-30)) try { File.Delete(f); } catch { }
    }
}

/// <summary>Secrets are encrypted for this machine (the service runs as LocalSystem).</summary>
public sealed class DpapiSecrets : ISecretProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("TimeVault.v1.target-password");
    public string Protect(string plain) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.LocalMachine));
    public string Unprotect(string value) =>
        Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(value), Entropy, DataProtectionScope.LocalMachine));
}

public sealed class WindowsProbe : ISystemProbe
{
    private TimeSpan _idle;
    private DateTime _idleReportedUtc = DateTime.MinValue;
    private (DateTime At, bool Value) _metered = (DateTime.MinValue, false);

    public void ReportIdle(TimeSpan idle) { _idle = idle; _idleReportedUtc = DateTime.UtcNow; }

    /// <summary>The tray reports idle time every few seconds; without reports nobody is logged in → treat as idle.</summary>
    public TimeSpan? UserIdle => DateTime.UtcNow - _idleReportedUtc < TimeSpan.FromMinutes(2) ? _idle : null;

    public PowerInfo GetPower()
    {
        if (!GetSystemPowerStatus(out var s)) return new PowerInfo(true, null);
        bool ac = s.ACLineStatus != 0; // 1 = online, 255 = unknown (desktop) → treat as AC
        int? pct = s.BatteryLifePercent == 255 || (s.BatteryFlag & 128) != 0 ? null : s.BatteryLifePercent;
        return new PowerInfo(ac, pct);
    }

    public bool IsProcessRunning(string name)
    {
        var procs = Process.GetProcessesByName(name);
        foreach (var p in procs) p.Dispose();
        return procs.Length > 0;
    }

    public bool IsMeteredNetwork()
    {
        if (DateTime.UtcNow - _metered.At < TimeSpan.FromMinutes(1)) return _metered.Value;
        bool value = false;
        try
        {
            var profile = Windows.Networking.Connectivity.NetworkInformation.GetInternetConnectionProfile();
            var cost = profile?.GetConnectionCost();
            value = cost != null && (cost.NetworkCostType is Windows.Networking.Connectivity.NetworkCostType.Fixed
                                        or Windows.Networking.Connectivity.NetworkCostType.Variable
                                     || cost.Roaming || cost.OverDataLimit);
        }
        catch { }
        _metered = (DateTime.UtcNow, value);
        return value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
        public int BatteryLifeTime, BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);
}
