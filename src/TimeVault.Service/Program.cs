using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using TimeVault.Core.Config;
using TimeVault.Core.Ipc;
using TimeVault.Core.Scheduling;
using TimeVault.Service;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(o => o.ServiceName = "TimeVault");
builder.Services.AddSingleton<FileLog>(_ => new FileLog(Paths.LogDir));
builder.Services.AddHostedService<Worker>();
builder.Build().Run();

namespace TimeVault.Service
{
    public static class Paths
    {
        public static string DataDir { get; } = Environment.GetEnvironmentVariable("TIMEVAULT_DATA")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "TimeVault");
        public static string ConfigFile => Path.Combine(DataDir, "config.json");
        public static string StateFile => Path.Combine(DataDir, "state.json");
        public static string HistoryFile => Path.Combine(DataDir, "history.jsonl");
        public static string RcloneConfig => Path.Combine(DataDir, "rclone.conf");
        public static string LogDir => Path.Combine(DataDir, "logs");
        public static string RcloneExe => Path.Combine(AppContext.BaseDirectory, "rclone.exe");
    }

    public sealed class Worker(FileLog log) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            Directory.CreateDirectory(Paths.DataDir);
            ProtectDataDir(log.Write);
            var version = typeof(Worker).Assembly.GetName().Version?.ToString(3) ?? "?";
            log.Write($"TimeVault služba startuje (verze {version}), data: {Paths.DataDir}");
            ChildProcessGuard.Enable(log.Write);

            var store = new ConfigStore(Paths.ConfigFile);
            if (!File.Exists(Paths.ConfigFile)) store.Save(store.Snapshot());
            else store.Save(store.Snapshot()); // persists v1 → v2 migration
            var secrets = new DpapiSecrets();
            var probe = new WindowsProbe();
            var connector = new TargetConnector(secrets, log.Write, store);
            using var engine = new VaultEngine(store, Paths.StateFile, connector, probe, secrets, log.Write,
                snapshots: new VssSnapshotProvider(), historyPath: Paths.HistoryFile)
            {
                Version = version,
                LogProvider = () => log.Tail(400),
            };
            engine.IdleReported += probe.ReportIdle;
            engine.ExtraHandler = new PlatformCommands(log.Write).HandleAsync;

            var server = new PipeServer(CreatePipe, engine.HandleAsync, log.Write);
            var serverTask = server.RunAsync(stoppingToken);

            while (!stoppingToken.IsCancellationRequested)
            {
                try { engine.Tick(); }
                catch (Exception ex) { log.Write("Chyba plánovače: " + ex); }
                try { await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken); } catch (OperationCanceledException) { }
            }
            log.Write("TimeVault služba se ukončuje.");
            await serverTask.ContinueWith(_ => { });
        }

        /// <summary>
        /// Stored passwords use machine-wide DPAPI and rclone.conf holds cloud tokens, so ordinary users must not read this folder
        /// (ProgramData is readable by everyone by default). Logs stay readable.
        /// </summary>
        private static void ProtectDataDir(Action<string> log)
        {
            try
            {
                const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
                var sec = new DirectorySecurity();
                sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                foreach (var sid in new[] { new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), WindowsIdentity.GetCurrent().User! }.Distinct())
                    sec.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
                new DirectoryInfo(Paths.DataDir).SetAccessControl(sec);

                var logs = Directory.CreateDirectory(Paths.LogDir);
                var ls = logs.GetAccessControl();
                ls.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
                logs.SetAccessControl(ls);
            }
            catch (Exception ex) { log("Nelze nastavit oprávnění datové složky: " + ex.Message); }
        }

        /// <summary>Only local, interactive users and admins may talk to the service.</summary>
        private static NamedPipeServerStream CreatePipe()
        {
            var sec = new PipeSecurity();
            sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
            sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
            sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
            sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
            return NamedPipeServerStreamAcl.Create(PipeClient.PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, sec);
        }
    }
}
