using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using TimeVault.Core.Config;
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

/// <summary>Passwords are encrypted for this machine (the service runs as LocalSystem).</summary>
public sealed class DpapiSecrets : ISecretProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("TimeVault.v1.target-password");
    public string Protect(string plain) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.LocalMachine));
    public string Unprotect(string value) =>
        Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(value), Entropy, DataProtectionScope.LocalMachine));
}

/// <summary>Connects SMB shares with stored credentials (WNetAddConnection2, no drive letter).</summary>
public sealed class SmbConnector(ISecretProtector secrets, Action<string> log) : ITargetConnector
{
    public string Connect(BackupTarget target)
    {
        var path = target.Path.Trim();
        if (string.IsNullOrEmpty(path)) throw new TargetUnavailableException("Cíl nemá zadanou cestu.");

        if (path.StartsWith(@"\\") && !string.IsNullOrWhiteSpace(target.UserName))
        {
            var share = ShareRoot(path);
            string? password = string.IsNullOrEmpty(target.ProtectedPassword) ? null : secrets.Unprotect(target.ProtectedPassword);
            var nr = new NETRESOURCE { dwType = RESOURCETYPE_DISK, lpRemoteName = share };
            int rc = WNetAddConnection2(ref nr, password, target.UserName, 0);
            if (rc == ERROR_SESSION_CREDENTIAL_CONFLICT || rc == ERROR_ALREADY_ASSIGNED)
            {
                // A connection with other credentials exists in this logon session – drop it and retry once.
                log($"{share}: konflikt přihlašovacích údajů (kód {rc}), připojuji znovu.");
                WNetCancelConnection2(share, 0, true);
                rc = WNetAddConnection2(ref nr, password, target.UserName, 0);
            }
            if (rc != 0 && rc != ERROR_ALREADY_ASSIGNED)
            {
                var msg = new Win32Exception(rc).Message;
                throw rc is ERROR_LOGON_FAILURE or ERROR_ACCESS_DENIED
                    ? new InvalidOperationException($"Přihlášení k {share} selhalo: {msg}")
                    : new TargetUnavailableException($"{share}: {msg}");
            }
        }

        try
        {
            Directory.CreateDirectory(path);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new TargetUnavailableException($"{path}: {ex.Message}", ex);
        }
    }

    /// <summary>\\server\share\a\b → \\server\share</summary>
    public static string ShareRoot(string unc)
    {
        var parts = unc.TrimStart('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? $@"\\{parts[0]}\{parts[1]}" : unc;
    }

    private const int RESOURCETYPE_DISK = 1;
    private const int ERROR_ACCESS_DENIED = 5;
    private const int ERROR_ALREADY_ASSIGNED = 85;
    private const int ERROR_LOGON_FAILURE = 1326;
    private const int ERROR_SESSION_CREDENTIAL_CONFLICT = 1219;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NETRESOURCE
    {
        public int dwScope, dwType, dwDisplayType, dwUsage;
        public string? lpLocalName, lpRemoteName, lpComment, lpProvider;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetAddConnection2(ref NETRESOURCE netResource, string? password, string? username, int flags);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetCancelConnection2(string name, int flags, bool force);
}

public sealed class WindowsProbe : ISystemProbe
{
    private TimeSpan _idle;
    private DateTime _idleReportedUtc = DateTime.MinValue;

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

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
        public int BatteryLifeTime, BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);
}
