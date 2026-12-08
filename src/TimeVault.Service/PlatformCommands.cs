using TimeVault.Core.Ipc;
using TimeVault.Storage;

namespace TimeVault.Service;

/// <summary>IPC commands that need Windows / bundled tools (drive list, rclone configuration).</summary>
public sealed class PlatformCommands(Action<string> log)
{
    public async Task<IpcResponse?> HandleAsync(IpcRequest req, CancellationToken ct)
    {
        await Task.Yield();
        switch (req.Command)
        {
            case Commands.ListDrives:
                return IpcResponse.Success(ListDrives());
            case Commands.RcloneProviders:
                RequireRclone();
                return IpcResponse.Success(RcloneConfig.Providers(Paths.RcloneExe));
            case Commands.RcloneListRemotes:
                RequireRclone();
                return IpcResponse.Success(RcloneConfig.ListRemotes(Paths.RcloneExe, Paths.RcloneConfig));
            case Commands.RcloneCreateRemote:
            {
                RequireRclone();
                var r = req.Get<RcloneRemoteRequest>();
                if (string.IsNullOrWhiteSpace(r.Name) || r.Name.Any(c => !(char.IsLetterOrDigit(c) || c is '-' or '_')))
                    throw new InvalidOperationException("Název připojení smí obsahovat jen písmena, čísla, - a _.");
                RcloneConfig.CreateRemote(Paths.RcloneExe, Paths.RcloneConfig, r.Name, r.Type, r.Options);
                log($"rclone: vytvořeno připojení '{r.Name}' ({r.Type}).");
                return IpcResponse.Success();
            }
            default:
                return null;
        }
    }

    private static void RequireRclone()
    {
        if (!File.Exists(Paths.RcloneExe)) throw new InvalidOperationException("rclone.exe chybí v instalaci TimeVault – přeinstaluj aplikaci.");
    }

    private static List<DriveInfoDto> ListDrives()
    {
        var system = Path.GetPathRoot(Environment.SystemDirectory);
        var list = new List<DriveInfoDto>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady || d.DriveType is not (DriveType.Removable or DriveType.Fixed)) continue;
                if (string.Equals(d.RootDirectory.FullName, system, StringComparison.OrdinalIgnoreCase)) continue;
                var id = TargetConnector.VolumeIdOf(d.RootDirectory.FullName);
                if (id == null) continue;
                list.Add(new DriveInfoDto
                {
                    VolumeId = id,
                    Label = string.IsNullOrWhiteSpace(d.VolumeLabel) ? null : d.VolumeLabel,
                    Letter = d.Name.TrimEnd('\\'),
                    TotalBytes = d.TotalSize,
                    FreeBytes = d.AvailableFreeSpace,
                    Removable = d.DriveType == DriveType.Removable,
                    FileSystem = d.DriveFormat,
                });
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return list;
    }
}
