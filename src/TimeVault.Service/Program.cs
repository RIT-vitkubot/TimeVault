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
        public static string LogDir => Path.Combine(DataDir, "logs");
    }

    public sealed class Worker(FileLog log) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            Directory.CreateDirectory(Paths.DataDir);
            log.Write($"TimeVault služba startuje (verze {typeof(Worker).Assembly.GetName().Version}), data: {Paths.DataDir}");

            var store = new ConfigStore(Paths.ConfigFile);
            if (!File.Exists(Paths.ConfigFile)) store.Save(store.Snapshot());
            var probe = new WindowsProbe();
            using var engine = new VaultEngine(store, Paths.StateFile, new SmbConnector(new DpapiSecrets(), log.Write), probe, new DpapiSecrets(), log.Write)
            {
                Version = typeof(Worker).Assembly.GetName().Version?.ToString(3) ?? "?",
                LogProvider = () => log.Tail(300),
            };
            engine.IdleReported += probe.ReportIdle;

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
