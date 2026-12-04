using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Vodia.Cti.Core.Security;

/// <summary>
/// File-system protections for the machine-wide data under %ProgramData%\VodiaCti.
/// %ProgramData% lets every user create files and folders (inherited "Users: create" ACE), so a folder
/// or temp file that a standard user created first would stay owned by that user. Everything written by
/// the elevated tools therefore (1) runs inside folders whose DACL is protected and whose owner is
/// Administrators, and (2) uses exclusively created temp files with a random name.
/// </summary>
public static class SecureFiles
{
    /// <summary>%ProgramData%\VodiaCti on Windows.</summary>
    public static string MachineDataDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "VodiaCti");

    /// <summary>Writes <paramref name="path"/> atomically via a new, exclusively created temp file next to it.</summary>
    public static void WriteAllBytesAtomic(string path, byte[] data)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var tmp = Path.Combine(dir, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(data);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>
    /// Data folder: SYSTEM/Administrators full control, LocalService (agent) and Users read-only.
    /// Logs folder: as above, but LocalService may modify. Both protected (no inherited ACEs), owner Administrators.
    /// Best effort for callers without administrator rights (they could not write there anyway).
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static void ProtectMachineDataDirectories(string dataDirectory)
    {
        ProtectDirectory(dataDirectory, [
            (WellKnownSidType.LocalSystemSid, FileSystemRights.FullControl),
            (WellKnownSidType.BuiltinAdministratorsSid, FileSystemRights.FullControl),
            (WellKnownSidType.LocalServiceSid, FileSystemRights.ReadAndExecute),
            (WellKnownSidType.BuiltinUsersSid, FileSystemRights.ReadAndExecute),
        ]);
        var logs = Path.Combine(dataDirectory, "logs");
        if (Directory.Exists(logs))
        {
            ProtectDirectory(logs, [
                (WellKnownSidType.LocalSystemSid, FileSystemRights.FullControl),
                (WellKnownSidType.BuiltinAdministratorsSid, FileSystemRights.FullControl),
                (WellKnownSidType.LocalServiceSid, FileSystemRights.Modify),
                (WellKnownSidType.BuiltinUsersSid, FileSystemRights.ReadAndExecute),
            ]);
        }
    }

    /// <summary>
    /// Creates the folder if needed, refuses junctions/symlinks, and sets owner Administrators plus a protected DACL.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static void ProtectDirectory(string path, IReadOnlyList<(WellKnownSidType Sid, FileSystemRights Rights)> rules)
    {
        var dir = new DirectoryInfo(path);
        if (!dir.Exists) dir.Create();
        dir.Refresh();
        if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new UnauthorizedAccessException($"'{path}' is a junction or symbolic link – refusing to use it");
        var security = new DirectorySecurity();
        security.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var (sid, rights) in rules)
        {
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), rights,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        }
        dir.SetAccessControl(security);
    }

    /// <summary>True if the file/folder is owned by Administrators, SYSTEM or LocalService (i.e. not by a standard user).</summary>
    [SupportedOSPlatform("windows")]
    public static bool IsOwnedByTrustedPrincipal(string path)
    {
        try
        {
            var owner = (File.Exists(path) ? (FileSystemSecurity)new FileInfo(path).GetAccessControl() : new DirectoryInfo(path).GetAccessControl())
                .GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            return owner is not null && (owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || owner.IsWellKnown(WellKnownSidType.LocalSystemSid)
                                         || owner.IsWellKnown(WellKnownSidType.LocalServiceSid));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException)
        {
            return false;
        }
    }
}
