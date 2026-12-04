using System.Runtime.Versioning;
using System.Security.Principal;
using System.ServiceProcess;
using Microsoft.Win32;
using Vodia.Cti.Core.Configuration;
using Vodia.Cti.Core.Security;
using Vodia.Cti.Providers.Vodia;

namespace Vodia.Cti.Tray;

/// <summary>Machine-wide setup steps (run elevated): test, save, TAPI registry, services.</summary>
[SupportedOSPlatform("windows")]
internal static class SetupService
{
    private const string TspKey = @"SOFTWARE\Vodia\UniversalCti";
    public static string ConfigPath => ConfigurationStore.DefaultPath();

    public static bool IsElevated()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static CtiConfiguration? LoadExisting()
    {
        try
        {
            // A config.json that a standard user planted (not owned by Administrators/SYSTEM) is ignored.
            return ConfigurationStore.LoadTrusted(ConfigPath);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static bool HasStoredPassword(CtiConfiguration c)
    {
        try
        {
            return CredentialStoreFactory.CreateDefault().TryGet(c.CredentialKey) is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            return false;
        }
    }

    /// <summary>Logs in with the given password (not yet stored) and reads the call list.</summary>
    public static async Task<(bool Ok, string Message)> TestAsync(CtiConfiguration c, string? password)
    {
        var secret = password;
        if (string.IsNullOrEmpty(secret))
        {
            try { secret = CredentialStoreFactory.CreateDefault().TryGet(c.CredentialKey); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException) { secret = null; }
        }
        if (string.IsNullOrEmpty(secret)) return (false, UiText.T("Bitte ein Passwort eingeben.", "Please enter a password."));
        var options = new VodiaClientOptions(new Uri(c.Pbx.Server), c.Pbx.Domain, c.Pbx.Extension, c.Pbx.Auth,
            c.Pbx.Auth == AuthMethod.UserSession ? c.EffectiveUsername : c.Pbx.Username!, TimeSpan.FromSeconds(15));
        using var client = new VodiaClient(options, () => secret);
        try
        {
            await client.LoginAsync(CancellationToken.None);
            using var calls = await client.GetCallsAsync(CancellationToken.None);
            return (true, UiText.T($"Verbindung erfolgreich: angemeldet als {c.EffectiveUsername}.", $"Connection OK: logged in as {c.EffectiveUsername}."));
        }
        catch (VodiaAuthenticationException ex)
        {
            return (false, UiText.T("Anmeldung abgelehnt. Bitte Nebenstelle/Anmeldename und Passwort (Web-Passwort der Nebenstelle) prüfen.",
                "Login rejected. Please check extension/login name and password (web password of the extension).") + "\n\n" + ex.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException or System.TimeoutException or VodiaApiException or System.Text.Json.JsonException or UriFormatException)
        {
            return (false, UiText.T("Die Telefonanlage ist nicht erreichbar. Bitte Adresse prüfen.", "The PBX is not reachable. Please check the address.")
                           + "\n\n" + Redactor.Redact(ex.Message));
        }
    }

    /// <summary>Tests every line (terminal-server mode: each extension with the admin login).</summary>
    public static async Task<(bool Ok, string Message)> TestAllAsync(CtiConfiguration c, string? password)
    {
        if (!c.IsMultiLine) return await TestAsync(c, password);
        var lines = new List<string>();
        var allOk = true;
        foreach (var line in c.EffectiveLines)
        {
            var (ok, message) = await TestAsync(c.ForLine(line), password);
            allOk &= ok;
            lines.Add((ok ? "✔ " : "✖ ") + UiText.T("Nebenstelle ", "Extension ") + line.Extension + (ok ? "" : ": " + message.Split('\n')[0]));
        }
        return (allOk, string.Join("\n", lines));
    }

    /// <returns>true if the TAPI line data changed (Telephony service restart needed).</returns>
    public static bool Save(CtiConfiguration c, string? password)
    {
        if (!string.IsNullOrEmpty(password)) CredentialStoreFactory.CreateDefault().Save(c.CredentialKey, password);
        ConfigurationStore.Save(c, ConfigPath);
        using var key = Registry.LocalMachine.OpenSubKey(TspKey, writable: true);
        if (key is null) return false; // TSP not installed
        var before = ReadTspLines(key);
        var lines = c.EffectiveLines.Select(l => (l.Extension, l.EffectiveLineName)).ToList();
        if (c.IsMultiLine)
        {
            // Read by the TSP at provider start: Lines = n, Extension<i>, LineName<i>.
            key.SetValue("Lines", lines.Count, RegistryValueKind.DWord);
            for (var i = 0; i < lines.Count; i++)
            {
                key.SetValue("Extension" + i, lines[i].Extension);
                key.SetValue("LineName" + i, lines[i].EffectiveLineName);
            }
            for (var i = lines.Count; key.GetValue("Extension" + i) is not null; i++)
            {
                key.DeleteValue("Extension" + i, false);
                key.DeleteValue("LineName" + i, false);
            }
        }
        else
        {
            key.DeleteValue("Lines", false);
            for (var i = 0; key.GetValue("Extension" + i) is not null; i++)
            {
                key.DeleteValue("Extension" + i, false);
                key.DeleteValue("LineName" + i, false);
            }
        }
        key.SetValue("Extension", lines[0].Extension);
        key.SetValue("LineName", lines[0].EffectiveLineName);
        return !before.SequenceEqual(lines);
    }

    private static List<(string, string)> ReadTspLines(RegistryKey key)
    {
        var n = key.GetValue("Lines") is int count ? count : 0;
        if (n == 0) return [((key.GetValue("Extension") as string) ?? "", (key.GetValue("LineName") as string) ?? "")];
        return Enumerable.Range(0, n).Select(i => (((key.GetValue("Extension" + i) as string) ?? ""), ((key.GetValue("LineName" + i) as string) ?? ""))).ToList();
    }

    /// <summary>Resolves "DOMAIN\user", "user@domain" or "user" to a SID; null if unknown.</summary>
    public static (string Sid, string Name)? ResolveUser(string input)
    {
        var name = input.Trim();
        if (name.Length == 0) return null;
        try
        {
            if (name.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase))
            {
                var sid = new SecurityIdentifier(name);
                return (sid.Value, SidToName(sid.Value));
            }
            var resolved = (SecurityIdentifier)new NTAccount(name).Translate(typeof(SecurityIdentifier));
            return (resolved.Value, SidToName(resolved.Value));
        }
        catch (Exception ex) when (ex is IdentityNotMappedException or ArgumentException or SystemException)
        {
            return null;
        }
    }

    public static string SidToName(string sid)
    {
        try
        {
            return new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value;
        }
        catch (Exception ex) when (ex is IdentityNotMappedException or ArgumentException or SystemException)
        {
            return sid;
        }
    }

    /// <summary>Makes sure the agent runs (automatic start) – it picks up the new configuration itself.</summary>
    public static void EnsureAgentRunning()
    {
        using var svc = new ServiceController("VodiaCtiAgent");
        try
        {
            if (svc.StartType != ServiceStartMode.Automatic)
            {
                using var sc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"), "config VodiaCtiAgent start= auto")
                    { CreateNoWindow = true, UseShellExecute = false });
                sc?.WaitForExit(10_000);
            }
            if (svc.Status is ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending)
            {
                svc.Start();
                svc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
            }
        }
        catch (InvalidOperationException)
        {
            // Service not installed (e.g. developer build) – nothing to do.
        }
    }

    /// <summary>
    /// Restarts the Telephony service so the TSP re-reads extension/line name. Running dependent
    /// services (e.g. RasMan – VPN/dial-up) are stopped first and started again afterwards.
    /// </summary>
    public static void RestartTelephony()
    {
        using var svc = new ServiceController("TapiSrv");
        var restartAfterwards = new List<string>();
        if (svc.Status == ServiceControllerStatus.Running)
        {
            foreach (var dependent in svc.DependentServices.Where(d => d.Status == ServiceControllerStatus.Running))
            {
                restartAfterwards.Add(dependent.ServiceName);
                dependent.Stop();
                dependent.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
            }
            svc.Stop();
            svc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
        }
        svc.Start();
        svc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
        foreach (var name in restartAfterwards)
        {
            using var dependent = new ServiceController(name);
            if (dependent.Status == ServiceControllerStatus.Stopped) dependent.Start();
        }
    }
}
