using System.Management;
using TimeVault.Core.Scheduling;

namespace TimeVault.Service;

/// <summary>
/// Volume Shadow Copy via WMI (Win32_ShadowCopy). The backup reads a frozen, consistent copy of the disk,
/// so files open in other programs (Outlook PST, databases, CAD) are backed up too.
/// </summary>
public sealed class VssSnapshotProvider : ISourceSnapshotProvider
{
    public ISourceSnapshot? TryCreate(string sourcePath, Action<string> log)
    {
        try
        {
            var full = Path.GetFullPath(sourcePath);
            var volume = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(volume) || volume.StartsWith(@"\\"))
            {
                log("  VSS: zdroj není na místním disku – stínová kopie se nepoužije.");
                return null;
            }

            using var cls = new ManagementClass(@"\\.\root\cimv2", "Win32_ShadowCopy", null);
            using var inParams = cls.GetMethodParameters("Create");
            inParams["Volume"] = volume;
            inParams["Context"] = "ClientAccessible";
            using var outParams = cls.InvokeMethod("Create", inParams, null);
            var rc = Convert.ToUInt32(outParams["ReturnValue"]);
            if (rc != 0)
            {
                log($"  VSS: nelze vytvořit stínovou kopii (kód {rc}{Explain(rc)}) – zálohuji přímo.");
                return null;
            }
            var id = (string)outParams["ShadowID"];
            using var searcher = new ManagementObjectSearcher($"SELECT * FROM Win32_ShadowCopy WHERE ID='{id}'");
            var shadow = searcher.Get().Cast<ManagementObject>().FirstOrDefault();
            if (shadow == null) { log("  VSS: stínová kopie zmizela."); return null; }
            var device = (string)shadow["DeviceObject"]; // \\?\GLOBALROOT\Device\HarddiskVolumeShadowCopyN
            var relative = full[volume.Length..];
            var root = Path.Combine(device + "\\", relative);
            if (!Directory.Exists(root)) { log($"  VSS: složka ve stínové kopii není vidět ({root})."); Delete(shadow, log); return null; }
            log($"  VSS: stínová kopie {id} disku {volume} vytvořena.");
            return new Snapshot(root, shadow, log);
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or PlatformNotSupportedException or IOException)
        {
            log("  VSS není k dispozici: " + ex.Message + " – zálohuji přímo.");
            return null;
        }
    }

    private static string Explain(uint rc) => rc switch
    {
        1 => ", přístup odepřen",
        5 => ", nepodporovaný kontext",
        6 => ", disk VSS nepodporuje",
        10 => ", jiná stínová kopie se právě vytváří",
        11 => ", nedostatek místa pro stínovou kopii",
        12 => ", dosažen max. počet kopií",
        _ => "",
    };

    private static void Delete(ManagementObject shadow, Action<string> log)
    {
        try { shadow.Delete(); }
        catch (Exception ex) { log("  VSS: nelze smazat stínovou kopii: " + ex.Message); }
        finally { shadow.Dispose(); }
    }

    private sealed class Snapshot(string root, ManagementObject shadow, Action<string> log) : ISourceSnapshot
    {
        public string Root => root;
        public void Dispose() => Delete(shadow, log);
    }
}
