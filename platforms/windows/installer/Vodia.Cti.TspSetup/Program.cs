using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32;

// tapi32.dll is resolved from System32 only (never from the application or current directory).
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

// vodia-tspsetup – registers/unregisters the TSP with the documented TAPI API.
//   vodia-tspsetup list
//   vodia-tspsetup install [--file vodiacti.tsp] --extension 101 [--line-name "Vodia Extension 101"] [--config-tool <path>]
//   vodia-tspsetup remove  [--file vodiacti.tsp]
// The TSP binary must already be in %SystemRoot%\System32 (the MSI copies it); lineAddProvider copies no files.

return TspSetup.Run(args);

[SupportedOSPlatform("windows")]
internal static class TspSetup
{
    private const string DefaultFile = "vodiacti.tsp";
    private const string RegistryKey = @"SOFTWARE\Vodia\UniversalCti";
    private const uint TapiApiVersion = 0x00020002;

    public static int Run(string[] args)
    {
        if (args.Length == 0) return Usage();
        try
        {
            var opts = ParseOptions(args.Skip(1).ToArray());
            return args[0] switch
            {
                "list" => List(),
                "install" => Install(opts),
                "remove" => Remove(opts),
                _ => Usage(),
            };
        }
        catch (TapiException ex)
        {
            Console.Error.WriteLine($"{ex.Message} (TAPI error 0x{ex.Code:X8} {Native.ErrorName(ex.Code)})");
            return 1;
        }
    }

    private static int Usage()
    {
        Console.Error.WriteLine("usage: vodia-tspsetup list | install --extension <ext> [--line-name <name>] [--file vodiacti.tsp] [--config-tool <exe>] | remove [--file vodiacti.tsp]");
        return 64;
    }

    private static readonly string[] KnownOptions = ["extension", "line-name", "file", "config-tool", "config-tool-args"];

    /// <summary>
    /// Strict "--name value" pairs: unknown or repeated options and a missing value are errors. The MSI passes
    /// installer properties to this SYSTEM-context helper; quotes inside a property value must not be able to
    /// add or override options (positional "last wins" parsing allowed exactly that).
    /// </summary>
    private static Dictionary<string, string> ParseOptions(string[] a)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (a.Length % 2 != 0) throw new TapiException("options must be given as --name value pairs", 0);
        for (var i = 0; i < a.Length; i += 2)
        {
            if (!a[i].StartsWith("--", StringComparison.Ordinal)) throw new TapiException($"unexpected argument '{a[i]}'", 0);
            var name = a[i][2..];
            if (!KnownOptions.Contains(name, StringComparer.OrdinalIgnoreCase)) throw new TapiException($"unknown option --{name}", 0);
            if (!d.TryAdd(name, a[i + 1])) throw new TapiException($"option --{name} given twice", 0);
        }
        return d;
    }

    /// <summary>Provider file: bare file name of a .tsp in System32 (lineAddProvider loads it into TapiSrv).</summary>
    private static string ValidProviderFile(Dictionary<string, string> o)
    {
        var file = o.GetValueOrDefault("file", DefaultFile);
        if (file.Length == 0 || file != Path.GetFileName(file) || !file.EndsWith(".tsp", StringComparison.OrdinalIgnoreCase)
            || file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new TapiException("--file must be the file name of a .tsp in System32 (no path)", 0);
        return file;
    }

    private static int List()
    {
        var providers = Native.GetProviders();
        Console.WriteLine($"{providers.Count} TAPI provider(s):");
        foreach (var (id, file) in providers) Console.WriteLine($"  {id,5}  {file}");
        return 0;
    }

    private static int Install(Dictionary<string, string> o)
    {
        RequireAdmin();
        var file = ValidProviderFile(o);
        // Optional: when installing by double-click, "vodia-cti setup" fills in the extension later.
        var extension = o.GetValueOrDefault("extension", "").Trim();
        if (extension.Length > 64 || extension.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')))
            throw new TapiException("--extension must be 1-64 characters [A-Za-z0-9._-]", 0);

        var systemPath = Path.Combine(Environment.SystemDirectory, file);
        if (!File.Exists(systemPath))
        {
            Console.Error.WriteLine($"{systemPath} not found. The installer must copy the TSP to System32 first.");
            return 2;
        }

        using (var key = Registry.LocalMachine.CreateSubKey(RegistryKey, writable: true))
        {
            // The MSI always passes --extension/--line-name, empty on upgrades and double-click installs:
            // empty means "not given", so values written by the setup wizard are kept.
            var lineName = o.GetValueOrDefault("line-name", "").Trim();
            if (lineName.Length > 100 || lineName.Any(c => char.IsControl(c) || c == '"'))
                throw new TapiException("--line-name must be at most 100 characters without quotes or control characters", 0);
            var lineNameGiven = lineName.Length > 0;
            if (!lineNameGiven) lineName = extension.Length > 0 ? $"Vodia Extension {extension}" : "Vodia Extension";
            if (extension.Length > 0 || key.GetValue("Extension") is null) key.SetValue("Extension", extension, RegistryValueKind.String);
            if (lineNameGiven || extension.Length > 0 || key.GetValue("LineName") is null) key.SetValue("LineName", lineName, RegistryValueKind.String);
            // ConfigTool is ShellExecuted by the TSP UI (e.g. in an administrator's telephony control panel):
            // only the product's own tools next to this helper, with a fixed argument, are accepted.
            if (o.TryGetValue("config-tool", out var tool)) key.SetValue("ConfigTool", ValidConfigTool(tool), RegistryValueKind.String);
            if (o.TryGetValue("config-tool-args", out var toolArgs))
            {
                if (toolArgs is not ("--setup" or "setup" or "")) throw new TapiException("--config-tool-args must be --setup", 0);
                key.SetValue("ConfigToolArgs", toolArgs, RegistryValueKind.String);
            }
        }

        var existing = Native.GetProviders().FirstOrDefault(p => string.Equals(Path.GetFileName(p.File), file, StringComparison.OrdinalIgnoreCase));
        if (existing.File is not null)
        {
            Console.WriteLine($"Provider already registered (id {existing.Id}); settings updated. Restart the Telephony service to apply a new line name.");
            return 0;
        }

        var id = Native.AddProvider(file);
        Console.WriteLine($"Provider {file} registered with permanent provider id {id}.");
        return 0;
    }

    private static int Remove(Dictionary<string, string> o)
    {
        RequireAdmin();
        var file = ValidProviderFile(o);
        var matches = Native.GetProviders().Where(p => string.Equals(Path.GetFileName(p.File), file, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var (id, _) in matches)
        {
            Native.RemoveProvider(id);
            Console.WriteLine($"Provider id {id} removed.");
        }
        if (matches.Count == 0) Console.WriteLine("Provider was not registered.");
        Registry.LocalMachine.DeleteSubKeyTree(RegistryKey, throwOnMissingSubKey: false);
        return 0;
    }

    private static string ValidConfigTool(string tool)
    {
        var full = Path.GetFullPath(tool);
        var own = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var name = Path.GetFileName(full);
        if (!string.Equals(Path.GetDirectoryName(full), own, StringComparison.OrdinalIgnoreCase)
            || !(name.Equals("VodiaCtiTray.exe", StringComparison.OrdinalIgnoreCase) || name.Equals("vodia-cti.exe", StringComparison.OrdinalIgnoreCase)))
            throw new TapiException($"--config-tool must be VodiaCtiTray.exe or vodia-cti.exe in {own}", 0);
        return full;
    }

    private static void RequireAdmin()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new TapiException("administrator rights are required (run elevated)", 0);
    }

    private sealed class TapiException(string message, int code) : Exception(message)
    {
        public int Code { get; } = code;
    }

    private static class Native
    {
        [DllImport("tapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "lineAddProviderW")]
        private static extern int lineAddProvider(string lpszProviderFilename, IntPtr hwndOwner, out uint lpdwPermanentProviderID);

        [DllImport("tapi32.dll")]
        private static extern int lineRemoveProvider(uint dwPermanentProviderID, IntPtr hwndOwner);

        [DllImport("tapi32.dll", EntryPoint = "lineGetProviderListW")]
        private static extern int lineGetProviderList(uint dwAPIVersion, IntPtr lpProviderList);

        public static uint AddProvider(string file)
        {
            var rc = lineAddProvider(file, IntPtr.Zero, out var id);
            if (rc != 0) throw new TapiException($"lineAddProvider({file}) failed", rc);
            return id;
        }

        public static void RemoveProvider(uint id)
        {
            var rc = lineRemoveProvider(id, IntPtr.Zero);
            if (rc != 0) throw new TapiException($"lineRemoveProvider({id}) failed", rc);
        }

        // LINEPROVIDERLIST { dwTotalSize, dwNeededSize, dwUsedSize, dwNumProviders, dwProviderListSize, dwProviderListOffset }
        // LINEPROVIDERENTRY { dwPermanentProviderID, dwProviderFilenameSize, dwProviderFilenameOffset }
        public static List<(uint Id, string File)> GetProviders()
        {
            var size = 4096;
            for (var attempt = 0; attempt < 4; attempt++)
            {
                var buffer = Marshal.AllocHGlobal(size);
                try
                {
                    for (var i = 0; i < size; i += 4) Marshal.WriteInt32(buffer, i, 0);
                    Marshal.WriteInt32(buffer, 0, size);
                    var rc = lineGetProviderList(TapiApiVersion, buffer);
                    if (rc != 0) throw new TapiException("lineGetProviderList failed", rc);
                    var needed = Marshal.ReadInt32(buffer, 4);
                    if (needed > size)
                    {
                        size = needed;
                        continue;
                    }
                    var count = Marshal.ReadInt32(buffer, 12);
                    var offset = Marshal.ReadInt32(buffer, 20);
                    var result = new List<(uint, string)>(count);
                    for (var n = 0; n < count; n++)
                    {
                        var entry = offset + n * 12;
                        var id = (uint)Marshal.ReadInt32(buffer, entry);
                        var nameSize = Marshal.ReadInt32(buffer, entry + 4);
                        var nameOffset = Marshal.ReadInt32(buffer, entry + 8);
                        var name = nameSize > 0 ? Marshal.PtrToStringUni(buffer + nameOffset, nameSize / 2).TrimEnd('\0') : "";
                        result.Add((id, name));
                    }
                    return result;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            throw new TapiException("provider list kept growing", 0);
        }

        // Values from tapi.h (Windows SDK 10.0.22621).
        public static string ErrorName(int code) => unchecked((uint)code) switch
        {
            0x8000000E => "LINEERR_INIFILECORRUPT",
            0x80000032 => "LINEERR_INVALPARAM",
            0x80000035 => "LINEERR_INVALPOINTER",
            0x80000043 => "LINEERR_NODRIVER",
            0x80000044 => "LINEERR_NOMEM",
            0x80000047 => "LINEERR_NOTREGISTERED",
            0x80000048 => "LINEERR_OPERATIONFAILED",
            0x80000049 => "LINEERR_OPERATIONUNAVAIL",
            0x8000004B => "LINEERR_RESOURCEUNAVAIL",
            0x80000056 => "LINEERR_NOMULTIPLEINSTANCE",
            _ => "",
        };
    }
}
