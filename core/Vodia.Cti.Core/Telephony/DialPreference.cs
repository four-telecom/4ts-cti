using Microsoft.Win32;

namespace Vodia.Cti.Core.Telephony;

/// <summary>Which device places outgoing calls started from the PC.</summary>
public enum DialDevice
{
    /// <summary>The PBX rings the extension's phone first (REST "remote-dial"), then calls the number.</summary>
    DeskPhone,

    /// <summary>The Vodia web phone (WebRTC) in the default browser places the call (makecall.htm).</summary>
    Browser,

    /// <summary>The Vodia Phone softphone app (Microsoft Store) places the call; it registers tel: in its package manifest.</summary>
    VodiaApp,
}

/// <summary>
/// Dial device preference (Windows): machine default chosen in the installer
/// (HKLM\SOFTWARE\VodiaUniversalCti\DialDevice), optional per-user override
/// (HKCU\Software\VodiaCti\DialDevice). Values: "desk" | "browser" | "app".
/// TAPI applications always dial through the desk phone (the TSP has no browser).
/// </summary>
public static class DialPreference
{
    public const string MachineKey = @"SOFTWARE\VodiaUniversalCti";
    public const string UserKey = @"Software\VodiaCti";
    public const string ValueName = "DialDevice";

    public static DialDevice? Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "desk" or "deskphone" or "phone" => DialDevice.DeskPhone,
        "browser" or "web" or "webrtc" => DialDevice.Browser,
        "app" or "vodiaapp" or "vodia-phone" or "vodiaphone" => DialDevice.VodiaApp,
        _ => null,
    };

    public static string ToValue(DialDevice device) => device switch { DialDevice.Browser => "browser", DialDevice.VodiaApp => "app", _ => "desk" };

    public static DialDevice? ReadMachine() => Read(machine: true);

    public static DialDevice? ReadUser() => Read(machine: false);

    /// <summary>
    /// Vodia Phone app (6.2.3): calls handed over by F8 hold (confirmed by the user 2026-11-19); calls
    /// handed over from the dial window were dropped after ~2 s. Set to false to hide the option again.
    /// </summary>
    public static bool VodiaAppSupported { get; } = true;

    /// <summary>User override, else machine default, else desk phone.</summary>
    public static DialDevice Effective => Supported(ReadUser()) ?? Supported(ReadMachine()) ?? DialDevice.DeskPhone;

    private static DialDevice? Supported(DialDevice? d) => d == DialDevice.VodiaApp && !VodiaAppSupported ? DialDevice.DeskPhone : d;

    /// <summary>Sets (or with null: removes) the per-user override.</summary>
    public static void WriteUser(DialDevice? device)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var key = Registry.CurrentUser.CreateSubKey(UserKey, writable: true);
        if (device is { } d) key.SetValue(ValueName, ToValue(d), RegistryValueKind.String);
        else key.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    private static DialDevice? Read(bool machine)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var root = RegistryKey.OpenBaseKey(machine ? RegistryHive.LocalMachine : RegistryHive.CurrentUser, RegistryView.Registry64);
            using var key = root.OpenSubKey(machine ? MachineKey : UserKey);
            return Parse(key?.GetValue(ValueName) as string);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }
}
