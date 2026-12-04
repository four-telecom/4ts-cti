using System.Globalization;

namespace Vodia.Cti.Tray;

/// <summary>German/English UI texts (OS UI language; override with VODIA_CTI_LANG=de|en).</summary>
internal static class UiText
{
    public static readonly bool German =
        (Environment.GetEnvironmentVariable("VODIA_CTI_LANG") ?? CultureInfo.CurrentUICulture.TwoLetterISOLanguageName)
        .StartsWith("de", StringComparison.OrdinalIgnoreCase);

    public static string T(string de, string en) => German ? de : en;

    public static string StatusText(string status) => status switch
    {
        "CONNECTED" => T("Verbunden", "Connected"),
        "CONNECTEDPOLLING" => T("Verbunden (Abfragebetrieb)", "Connected (polling)"),
        "CONNECTING" => T("Verbinde …", "Connecting …"),
        "RECONNECTING" => T("Verbindung unterbrochen – verbinde neu …", "Connection lost – reconnecting …"),
        "AUTHENTICATIONFAILED" => T("Anmeldung an der Telefonanlage fehlgeschlagen", "PBX login failed"),
        "CONFIGURATIONERROR" => T("Konfiguration fehlerhaft", "Configuration error"),
        "NOTCONFIGURED" => T("Noch nicht eingerichtet", "Not set up yet"),
        "AGENTDOWN" => T("Hintergrunddienst nicht erreichbar", "Background service not reachable"),
        "NOLINE" => T("Diesem Windows-Benutzer ist keine Nebenstelle zugeordnet – bitte an den Administrator wenden", "No extension is assigned to this Windows user – please contact your administrator"),
        _ => status,
    };

    public static string CallState(string state) => state switch
    {
        "DIALING" => T("Wählt (Ihr Telefon klingelt)", "Dialing (your phone rings)"),
        "RINGBACK" => T("Klingelt bei Gegenstelle", "Ringing remote party"),
        "OFFERING" => T("Eingehender Anruf", "Incoming call"),
        "CONNECTED" => T("Verbunden", "Connected"),
        "ONHOLD" => T("Gehalten", "On hold"),
        "DISCONNECTED" => T("Beendet", "Ended"),
        _ => state,
    };
}
