using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace Vodia.Cti.Core.Security;

public interface ICredentialStore
{
    void Save(string key, string secret);
    string? TryGet(string key);
    bool Delete(string key);
}

public static class CredentialStoreFactory
{
    public static ICredentialStore CreateDefault()
    {
        if (OperatingSystem.IsWindows()) return new DpapiCredentialStore(DpapiCredentialStore.DefaultDirectory());
        if (OperatingSystem.IsLinux()) return new SecretServiceCredentialStore();
        if (OperatingSystem.IsMacOS()) return new MacKeychainCredentialStore();
        throw new PlatformNotSupportedException("no secure credential store for this platform");
    }
}

/// <summary>
/// Windows: secrets are encrypted with DPAPI (machine scope, so the agent service and an
/// administrator running the configuration tool can both use them) and stored in files whose
/// ACL only grants SYSTEM, Administrators and LOCAL SERVICE (the agent's service account).
/// The ACL is what restricts access; DPAPI machine scope protects the data at rest/offline.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiCredentialStore : ICredentialStore
{
    private static readonly byte[] Entropy = "Vodia.Cti.CredentialStore.v1"u8.ToArray();
    private readonly string _directory;
    private readonly DataProtectionScope _scope;

    public DpapiCredentialStore(string directory, DataProtectionScope scope = DataProtectionScope.LocalMachine)
    {
        _directory = directory;
        _scope = scope;
    }

    public static string DefaultDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "VodiaCti", "credentials");

    public void Save(string key, string secret)
    {
        EnsureDirectory();
        var plain = Encoding.UTF8.GetBytes(secret);
        try
        {
            var cipher = ProtectedData.Protect(plain, Entropy, _scope);
            // Exclusive random temp file inside the protected folder: a pre-planted file can never become the credential.
            SecureFiles.WriteAllBytesAtomic(PathFor(key), cipher);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public string? TryGet(string key)
    {
        var path = PathFor(key);
        if (!File.Exists(path)) return null;
        var plain = ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, _scope);
        try
        {
            return Encoding.UTF8.GetString(plain);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public bool Delete(string key)
    {
        var path = PathFor(key);
        if (!File.Exists(path)) return false;
        File.Delete(path);
        return true;
    }

    private string PathFor(string key)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32].ToLowerInvariant();
        return Path.Combine(_directory, hash + ".bin");
    }

    /// <summary>
    /// Machine scope: the parent (%ProgramData%\VodiaCti) is locked down first, then the credentials folder gets
    /// owner Administrators and a protected DACL. Setting the owner matters: a standard user who created the
    /// folder before the first setup would otherwise keep WRITE_DAC as owner. Existing files that are not owned
    /// by a trusted principal are removed (they could have been planted).
    /// </summary>
    private void EnsureDirectory()
    {
        if (_scope != DataProtectionScope.LocalMachine)
        {
            Directory.CreateDirectory(_directory);
            return;
        }
        try
        {
            var parent = Path.GetDirectoryName(Path.GetFullPath(_directory))!;
            if (string.Equals(parent, Path.GetFullPath(SecureFiles.MachineDataDirectory()), StringComparison.OrdinalIgnoreCase))
                SecureFiles.ProtectMachineDataDirectories(parent);
            SecureFiles.ProtectDirectory(_directory, [
                (WellKnownSidType.LocalSystemSid, FileSystemRights.FullControl),
                (WellKnownSidType.BuiltinAdministratorsSid, FileSystemRights.FullControl),
                (WellKnownSidType.LocalServiceSid, FileSystemRights.ReadAndExecute),
            ]);
            foreach (var f in Directory.EnumerateFiles(_directory))
                if (!SecureFiles.IsOwnedByTrustedPrincipal(f)) File.Delete(f);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new UnauthorizedAccessException(
                $"cannot protect credential directory '{_directory}' – run the configuration tool as administrator", ex);
        }
    }
}

/// <summary>
/// Linux: freedesktop Secret Service via the <c>secret-tool</c> CLI (libsecret). The secret is
/// passed on stdin, never on the command line.
/// </summary>
public sealed class SecretServiceCredentialStore : ICredentialStore
{
    public void Save(string key, string secret)
    {
        var (code, _, err) = Run(["store", "--label", "4TS CTI", "service", "vodia-cti", "account", key], secret);
        if (code != 0) throw new InvalidOperationException($"secret-tool store failed: {err.Trim()}");
    }

    public string? TryGet(string key)
    {
        var (code, output, _) = Run(["lookup", "service", "vodia-cti", "account", key], null);
        return code == 0 && output.Length > 0 ? output.TrimEnd('\n') : null;
    }

    public bool Delete(string key) => Run(["clear", "service", "vodia-cti", "account", key], null).Code == 0;

    private static (int Code, string Output, string Error) Run(string[] args, string? stdin)
    {
        var psi = new ProcessStartInfo("secret-tool")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process? started;
        try
        {
            started = Process.Start(psi);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new InvalidOperationException("secret-tool not found – install libsecret-tools (Debian/Ubuntu) or libsecret (Fedora)", ex);
        }
        using var p = started ?? throw new InvalidOperationException("secret-tool could not be started (install libsecret-tools)");
        if (stdin is not null) p.StandardInput.Write(stdin);
        p.StandardInput.Close();
        var output = p.StandardOutput.ReadToEnd();
        var error = p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output, error);
    }
}

/// <summary>
/// macOS: generic password item in the user's default (login) keychain via the Keychain Services
/// C API of Security.framework. The <c>security</c> CLI is not used because it would need the
/// password as a command-line argument (forbidden by SECURITY.md).
/// The SecKeychain*GenericPassword functions are deprecated by Apple but still shipped; migrating
/// to SecItem* (CFDictionary based) is planned. NOT YET TESTED ON macOS.
/// </summary>
[SupportedOSPlatform("macos")]
public sealed class MacKeychainCredentialStore : ICredentialStore
{
    private const string Service = "vodia-cti";
    private const int ErrSecItemNotFound = -25300;
    private const string SecurityLib = "/System/Library/Frameworks/Security.framework/Security";
    private const string CoreFoundationLib = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    [System.Runtime.InteropServices.DllImport(SecurityLib)]
    private static extern int SecKeychainFindGenericPassword(IntPtr keychainOrArray, uint serviceNameLength, byte[] serviceName,
        uint accountNameLength, byte[] accountName, out uint passwordLength, out IntPtr passwordData, out IntPtr itemRef);

    [System.Runtime.InteropServices.DllImport(SecurityLib)]
    private static extern int SecKeychainAddGenericPassword(IntPtr keychain, uint serviceNameLength, byte[] serviceName,
        uint accountNameLength, byte[] accountName, uint passwordLength, byte[] passwordData, IntPtr itemRef);

    [System.Runtime.InteropServices.DllImport(SecurityLib)]
    private static extern int SecKeychainItemModifyAttributesAndData(IntPtr itemRef, IntPtr attrList, uint length, byte[] data);

    [System.Runtime.InteropServices.DllImport(SecurityLib)]
    private static extern int SecKeychainItemFreeContent(IntPtr attrList, IntPtr data);

    [System.Runtime.InteropServices.DllImport(SecurityLib)]
    private static extern int SecKeychainItemDelete(IntPtr itemRef);

    [System.Runtime.InteropServices.DllImport(CoreFoundationLib)]
    private static extern void CFRelease(IntPtr cf);

    private static readonly byte[] ServiceBytes = Encoding.UTF8.GetBytes(Service);

    public void Save(string key, string secret)
    {
        var account = Encoding.UTF8.GetBytes(key);
        var data = Encoding.UTF8.GetBytes(secret);
        try
        {
            var rc = SecKeychainFindGenericPassword(IntPtr.Zero, (uint)ServiceBytes.Length, ServiceBytes, (uint)account.Length, account,
                out _, out var existing, out var item);
            if (rc == 0)
            {
                SecKeychainItemFreeContent(IntPtr.Zero, existing);
                try
                {
                    Check(SecKeychainItemModifyAttributesAndData(item, IntPtr.Zero, (uint)data.Length, data), "update");
                }
                finally
                {
                    CFRelease(item);
                }
                return;
            }
            if (rc != ErrSecItemNotFound) Check(rc, "lookup");
            Check(SecKeychainAddGenericPassword(IntPtr.Zero, (uint)ServiceBytes.Length, ServiceBytes, (uint)account.Length, account,
                (uint)data.Length, data, IntPtr.Zero), "add");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
        }
    }

    public string? TryGet(string key)
    {
        var account = Encoding.UTF8.GetBytes(key);
        var rc = SecKeychainFindGenericPassword(IntPtr.Zero, (uint)ServiceBytes.Length, ServiceBytes, (uint)account.Length, account,
            out var length, out var data, out var item);
        if (rc == ErrSecItemNotFound) return null;
        Check(rc, "lookup");
        try
        {
            var buffer = new byte[length];
            System.Runtime.InteropServices.Marshal.Copy(data, buffer, 0, (int)length);
            try
            {
                return Encoding.UTF8.GetString(buffer);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(buffer);
            }
        }
        finally
        {
            SecKeychainItemFreeContent(IntPtr.Zero, data);
            CFRelease(item);
        }
    }

    public bool Delete(string key)
    {
        var account = Encoding.UTF8.GetBytes(key);
        var rc = SecKeychainFindGenericPassword(IntPtr.Zero, (uint)ServiceBytes.Length, ServiceBytes, (uint)account.Length, account,
            out _, out var data, out var item);
        if (rc == ErrSecItemNotFound) return false;
        Check(rc, "lookup");
        SecKeychainItemFreeContent(IntPtr.Zero, data);
        try
        {
            Check(SecKeychainItemDelete(item), "delete");
            return true;
        }
        finally
        {
            CFRelease(item);
        }
    }

    private static void Check(int status, string what)
    {
        if (status != 0) throw new InvalidOperationException($"macOS Keychain {what} failed (OSStatus {status})");
    }
}

/// <summary>In-memory store for tests and the mock environment only.</summary>
public sealed class InMemoryCredentialStore : ICredentialStore
{
    private readonly Dictionary<string, string> _secrets = new(StringComparer.Ordinal);
    public void Save(string key, string secret) { lock (_secrets) _secrets[key] = secret; }
    public string? TryGet(string key) { lock (_secrets) return _secrets.GetValueOrDefault(key); }
    public bool Delete(string key) { lock (_secrets) return _secrets.Remove(key); }
}
