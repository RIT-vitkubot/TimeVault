using System.ComponentModel;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using TimeVault.Core.Config;
using TimeVault.Core.Scheduling;
using TimeVault.Core.Storage;
using TimeVault.Storage;

namespace TimeVault.Service;

/// <summary>Opens any kind of target as <see cref="IBackupStorage"/>.</summary>
public sealed class TargetConnector(ISecretProtector secrets, Action<string> log, ConfigStore config) : ITargetConnector
{
    public IBackupStorage Open(BackupTarget target) => target.Kind switch
    {
        TargetKind.Folder => OpenFolder(target),
        TargetKind.ExternalDrive => OpenExternal(target),
        _ => StorageFactory.Open(target, secrets.Unprotect, new RcloneOptions(Paths.RcloneExe, Paths.RcloneConfig), log,
            fp => RememberHostKey(target.Id, fp)),
    };

    /// <summary>SFTP trust-on-first-use: store the server's key fingerprint so later changes are detected.</summary>
    private void RememberHostKey(string targetId, string fingerprint)
    {
        var cfg = config.Snapshot();
        var t = cfg.FindTarget(targetId);
        if (t == null || t.HostKeyFingerprint != null) return;
        t.HostKeyFingerprint = fingerprint;
        config.Save(cfg);
        log($"SFTP {t.Host}: uložen otisk klíče serveru {fingerprint}");
    }

    public bool? QuickCheck(BackupTarget target)
    {
        switch (target.Kind)
        {
            case TargetKind.ExternalDrive:
                return FindVolumeRoot(target.VolumeId) != null;
            case TargetKind.Folder:
                if (target.Path.StartsWith(@"\\"))
                {
                    var host = target.Path.TrimStart('\\').Split('\\')[0];
                    return TcpOpen(host, 445);
                }
                var root = Path.GetPathRoot(target.Path);
                return string.IsNullOrEmpty(root) || Directory.Exists(root);
            case TargetKind.Sftp:
                return string.IsNullOrEmpty(target.Host) ? false : TcpOpen(target.Host!, target.Port > 0 ? target.Port : 22);
            case TargetKind.WebDav:
                return Uri.TryCreate(target.Url, UriKind.Absolute, out var u) ? TcpOpen(u.Host, u.Port) : false;
            case TargetKind.S3:
                if (string.IsNullOrWhiteSpace(target.Endpoint)) return TcpOpen("s3.amazonaws.com", 443);
                return Uri.TryCreate(target.Endpoint!.Contains("://") ? target.Endpoint : "https://" + target.Endpoint, UriKind.Absolute, out var e)
                    ? TcpOpen(e.Host, e.Port) : false;
            default:
                return null; // rclone: unknown until we try
        }
    }

    private static bool TcpOpen(string host, int port)
    {
        try
        {
            using var c = new TcpClient();
            return c.ConnectAsync(host, port).Wait(TimeSpan.FromSeconds(2)) && c.Connected;
        }
        catch { return false; }
    }

    // ------------------------------------------------------------------ folder / SMB

    private IBackupStorage OpenFolder(BackupTarget target)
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

        try { return new FileSystemStorage(path); }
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

    // ------------------------------------------------------------------ external drive

    private static IBackupStorage OpenExternal(BackupTarget target)
    {
        var root = FindVolumeRoot(target.VolumeId)
                   ?? throw new TargetUnavailableException($"Externí disk {target.VolumeLabel ?? ""} není připojený.");
        var folder = string.IsNullOrWhiteSpace(target.Path) ? "TimeVault" : target.Path.Trim().Trim('\\', '/');
        try { return new FileSystemStorage(Path.Combine(root, folder)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new TargetUnavailableException($"{root}: {ex.Message}", ex);
        }
    }

    /// <summary>Volume GUID path → current mount point (e.g. "E:\"), or null when the disk isn't connected.</summary>
    public static string? FindVolumeRoot(string? volumeId)
    {
        if (string.IsNullOrWhiteSpace(volumeId)) return null;
        var vol = volumeId.EndsWith('\\') ? volumeId : volumeId + "\\";
        var buffer = new char[1024];
        if (!GetVolumePathNamesForVolumeName(vol, buffer, buffer.Length, out var len) || len <= 1) return null;
        var first = new string(buffer, 0, (int)len).Split('\0', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return first != null && Directory.Exists(first) ? first : null;
    }

    public static string? VolumeIdOf(string mountPoint)
    {
        var sb = new StringBuilder(64);
        return GetVolumeNameForVolumeMountPoint(mountPoint.EndsWith('\\') ? mountPoint : mountPoint + "\\", sb, sb.Capacity) ? sb.ToString() : null;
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

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumePathNamesForVolumeName(string volumeName, [Out] char[] volumePathNames, int bufferLength, out uint returnLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string mountPoint, StringBuilder volumeName, int bufferLength);
}
