using System.Globalization;

namespace Vodia.Cti.Cli;

/// <summary>Minimal DE/EN message catalogue (UI language from the OS, override with VODIA_CTI_LANG=de|en).</summary>
internal static class Text
{
    // Unix builds run in invariant-globalization mode (no libicu dependency), so the POSIX locale
    // variables are consulted there instead of CurrentUICulture.
    private static readonly bool German = DetectGerman();

    private static bool DetectGerman()
    {
        var explicitLang = Environment.GetEnvironmentVariable("VODIA_CTI_LANG");
        if (!string.IsNullOrEmpty(explicitLang)) return explicitLang.StartsWith("de", StringComparison.OrdinalIgnoreCase);
        if (!OperatingSystem.IsWindows())
        {
            foreach (var v in new[] { "LC_ALL", "LC_MESSAGES", "LANG" })
                if (Environment.GetEnvironmentVariable(v) is { Length: > 0 } posix)
                    return posix.StartsWith("de", StringComparison.OrdinalIgnoreCase);
        }
        return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "de";
    }

    private static readonly Dictionary<string, (string En, string De)> Messages = new()
    {
        ["usage"] = ("Usage", "Aufruf"),
        ["config.saved"] = ("Configuration saved to {0}", "Konfiguration gespeichert unter {0}"),
        ["config.invalid"] = ("Configuration is invalid:", "Konfiguration ist ungültig:"),
        ["config.missing"] = ("No configuration found at {0}. Run 'vodia-cti config init' first.", "Keine Konfiguration unter {0}. Bitte zuerst 'vodia-cti config init' ausführen."),
        ["cred.prompt"] = ("Password for {0}: ", "Passwort für {0}: "),
        ["cred.saved"] = ("Password stored securely ({0}).", "Passwort sicher gespeichert ({0})."),
        ["cred.deleted"] = ("Stored password deleted.", "Gespeichertes Passwort gelöscht."),
        ["cred.none"] = ("No stored password.", "Kein gespeichertes Passwort vorhanden."),
        ["cred.empty"] = ("Empty password – nothing stored.", "Leeres Passwort – nichts gespeichert."),
        ["test.ok"] = ("Connection OK: logged in, session valid, {0} active call(s).", "Verbindung OK: angemeldet, Sitzung gültig, {0} aktive(s) Gespräch(e)."),
        ["test.auth"] = ("Authentication failed: {0}", "Anmeldung fehlgeschlagen: {0}"),
        ["test.fail"] = ("Connection failed: {0}", "Verbindung fehlgeschlagen: {0}"),
        ["agent.down"] = ("The CTI agent is not running or not reachable ({0}).", "Der CTI-Agent läuft nicht oder ist nicht erreichbar ({0})."),
        ["dial.confirm"] = ("Dial {0} via extension {1}? [y/N] ", "{0} über Nebenstelle {1} wählen? [j/N] "),
        ["dial.browser"] = ("Opening the Vodia web phone in the browser to call {0}.", "Vodia-Webtelefon im Browser wird geöffnet, um {0} anzurufen."),
        ["dial.app"] = ("Note: the command line dials via the PBX call-back (your registered phones ring); the tray app hands calls to the Vodia Phone app.", "Hinweis: Die Befehlszeile wählt per Rückruf über die Anlage (Ihre angemeldeten Telefone klingeln); an die Vodia Phone App übergibt nur die Taskleisten-App."),
        ["dial.cancel"] = ("Cancelled.", "Abgebrochen."),
        ["dial.ok"] = ("Call started (call id {0}).", "Anruf gestartet (Call-ID {0})."),
        ["cmd.fail"] = ("Command failed: {0} {1}", "Befehl fehlgeschlagen: {0} {1}"),
        ["diag.saved"] = ("Sanitised diagnostic report written to {0}", "Bereinigter Diagnosebericht gespeichert unter {0}"),
        ["setup.title"] = ("4TS CTI für Vodia setup – press Enter to keep the value in [brackets].", "4TS CTI für Vodia Einrichtung – Enter übernimmt den Wert in [Klammern]."),
        ["setup.admin"] = ("Please run 'vodia-cti setup' in an administrator console (configuration and credentials are machine-wide).", "Bitte 'vodia-cti setup' in einer Administrator-Konsole ausführen (Konfiguration und Zugangsdaten gelten für den ganzen Rechner)."),
        ["setup.server"] = ("PBX address (https://host[:port])", "PBX-Adresse (https://host[:port])"),
        ["setup.domain"] = ("Tenant / domain", "Mandant / Domain"),
        ["setup.extension"] = ("Extension", "Nebenstelle"),
        ["setup.auth"] = ("Login: 1 = extension account, 2 = admin creates extension session, 3 = admin Basic auth", "Anmeldung: 1 = Konto der Nebenstelle, 2 = Admin erzeugt Nebenstellen-Session, 3 = Admin Basic-Auth"),
        ["setup.user"] = ("Login name", "Anmeldename"),
        ["setup.admin.user"] = ("Admin account", "Admin-Konto"),
        ["setup.linename"] = ("Name of the phone line", "Name der Telefonleitung"),
        ["setup.keep"] = ("(Enter = keep stored password) ", "(Enter = gespeichertes Passwort behalten) "),
        ["setup.tapirestart"] = ("TAPI line settings changed – restart the Telephony service to apply: Restart-Service TapiSrv -Force", "TAPI-Leitungsdaten geändert – zum Übernehmen den Telefoniedienst neu starten: Restart-Service TapiSrv -Force"),
        ["setup.done"] = ("Setup complete. The agent picks up the new configuration automatically within a few seconds.", "Einrichtung abgeschlossen. Der Agent übernimmt die neue Konfiguration automatisch innerhalb weniger Sekunden."),
        ["setup.check"] = ("Configuration saved, but the connection test failed – check address, account and password, then run 'vodia-cti setup' again.", "Konfiguration gespeichert, aber der Verbindungstest ist fehlgeschlagen – Adresse, Konto und Passwort prüfen und 'vodia-cti setup' erneut ausführen."),
        ["monitor"] =("Monitoring events – press Ctrl+C to stop.", "Ereignisse werden angezeigt – Strg+C zum Beenden."),
    };

    public static string T(string key, params object?[] args)
    {
        var (en, de) = Messages.TryGetValue(key, out var m) ? m : (key, key);
        return string.Format(CultureInfo.CurrentCulture, German ? de : en, args);
    }

    public static bool IsYes(string? answer) =>
        answer?.Trim().ToLowerInvariant() is "y" or "yes" or "j" or "ja";
}
