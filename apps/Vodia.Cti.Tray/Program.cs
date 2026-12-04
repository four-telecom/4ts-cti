using System.Diagnostics;
using System.ComponentModel;
using Vodia.Cti.Tray;

// VodiaCtiTray.exe              notification-area app (one instance per user session)
// VodiaCtiTray.exe --autostart  same, started with Windows (HKLM Run): exits if the user switched that off
// VodiaCtiTray.exe --setup      guided setup (elevates itself via UAC; machine-wide settings)
internal static class Program
{
    private const string MutexName = @"Local\VodiaCtiTray";
    internal const string ShowEventName = @"Local\VodiaCtiTray.Show";

    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        // tel: link (VodiaCti.Tel → VodiaCtiTray.exe --tel "%1"): confirm and dial, then exit.
        if (args.Length >= 2 && args[0] == "--tel") return TelLinks.Run(args[1]);

        // Start with Windows (one Run entry for all users): each user decides in the options.
        if (args.Contains("--autostart") && !UserSettings.Load().AutoStart) return 0;

        if (args.Contains("--setup"))
        {
            var sidIndex = Array.IndexOf(args, "--user-sid");
            var sid = sidIndex >= 0 && sidIndex + 1 < args.Length && Vodia.Cti.Core.Configuration.ConfigurationValidator.IsSid(args[sidIndex + 1]) ? args[sidIndex + 1] : null;
            // Never resolve programs from a working directory the (lower-trust) launcher chose.
            Environment.CurrentDirectory = Environment.SystemDirectory;
            if (!SetupService.IsElevated())
            {
                sid ??= System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
                try
                {
                    Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--setup --user-sid {sid}") { UseShellExecute = true, Verb = "runas", WorkingDirectory = AppContext.BaseDirectory });
                }
                catch (Win32Exception)
                {
                    // UAC cancelled
                }
                return 0;
            }
            Application.Run(new SetupWizard(sid));
            return 0;
        }

        using var mutex = new Mutex(true, MutexName, out var first);
        using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        // Started by the installer ("4TS CTI jetzt starten und einrichten"): open the guided setup
        // immediately when this machine has no configuration yet.
        var afterInstall = args.Contains("--after-install");
        if (!first)
        {
            showEvent.Set(); // already running: setup if needed, dial window if enabled, otherwise a hint
            return 0;
        }

        var context = new TrayContext();
        var ui = SynchronizationContext.Current!;
        if (afterInstall && SetupService.LoadExisting() is null) ui.Post(_ => context.StartSetup(), null);
        var waiter = new Thread(() =>
        {
            while (showEvent.WaitOne()) ui.Post(_ => context.OnSecondStart(), null);
        }) { IsBackground = true, Name = "show-signal" };
        waiter.Start();
        Application.Run(context);
        return 0;
    }
}
