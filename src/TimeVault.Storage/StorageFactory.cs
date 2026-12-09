using TimeVault.Core.Config;
using TimeVault.Core.Storage;

namespace TimeVault.Storage;

/// <summary>Opens network targets (SFTP, S3, WebDAV, rclone). Folder / ExternalDrive are handled by the Windows service itself.</summary>
public static class StorageFactory
{
    /// <param name="unprotect">Decrypts <see cref="BackupTarget.ProtectedPassword"/> / <see cref="BackupTarget.ProtectedPrivateKey"/> (DPAPI in the service).</param>
    /// <param name="onHostKeyLearned">SFTP trust-on-first-use: called with the SHA-256 fingerprint when the target had none; the caller should persist it into <see cref="BackupTarget.HostKeyFingerprint"/>.</param>
    /// <exception cref="TimeVault.Core.Scheduling.TargetUnavailableException">Server unreachable.</exception>
    /// <exception cref="InvalidOperationException">Wrong credentials, missing bucket, changed host key, …</exception>
    public static IBackupStorage Open(BackupTarget t, Func<string, string> unprotect, RcloneOptions? rclone, Action<string> log, Action<string>? onHostKeyLearned)
    {
        ArgumentNullException.ThrowIfNull(t);
        string? Secret(string? p) => string.IsNullOrEmpty(p) ? null : unprotect(p);

        switch (t.Kind)
        {
            case TargetKind.Sftp:
                if (string.IsNullOrWhiteSpace(t.Host)) throw new InvalidOperationException("U SFTP cíle chybí adresa serveru.");
                return new SftpStorage(t.Host!, t.Port <= 0 ? 22 : t.Port, t.UserName ?? "", Secret(t.ProtectedPassword), Secret(t.ProtectedPrivateKey),
                    null, t.Path ?? "", t.HostKeyFingerprint, fp =>
                    {
                        log($"SFTP {t.Host}: nový server, uložen otisk klíče SHA256:{fp}");
                        onHostKeyLearned?.Invoke(fp);
                    });

            case TargetKind.S3:
                if (string.IsNullOrWhiteSpace(t.Bucket)) throw new InvalidOperationException("U S3 cíle chybí název bucketu.");
                return new S3Storage(t.Endpoint, t.Region, t.Bucket!, t.Path, t.UserName ?? "", Secret(t.ProtectedPassword) ?? "");

            case TargetKind.WebDav:
                if (string.IsNullOrWhiteSpace(t.Url)) throw new InvalidOperationException("U WebDAV cíle chybí adresa.");
                return new WebDavStorage(t.Url!, t.Path, t.UserName, Secret(t.ProtectedPassword));

            case TargetKind.Rclone:
                if (rclone == null || !File.Exists(rclone.ExePath))
                    throw new InvalidOperationException("rclone není nainstalovaný – cíl přes rclone nejde použít.");
                if (string.IsNullOrWhiteSpace(t.RcloneRemote)) throw new InvalidOperationException("U rclone cíle chybí název remotu.");
                return new RcloneStorage(rclone.ExePath, rclone.ConfigPath, t.RcloneRemote!, t.Path, log);

            default:
                throw new NotSupportedException($"Cíl typu {t.Kind} otevírá přímo služba TimeVault, ne StorageFactory.");
        }
    }

    /// <summary>Whether <see cref="Open"/> handles this kind.</summary>
    public static bool Handles(TargetKind kind) => kind is TargetKind.Sftp or TargetKind.S3 or TargetKind.WebDav or TargetKind.Rclone;
}
