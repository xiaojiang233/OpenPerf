using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace OpenPerf.Core.Windows;

[SupportedOSPlatform("windows")]
internal static class WindowsProtectedPaths
{
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier SystemAccount = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier TrustedInstaller =
        new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

    public static void RequireDirectory(string path, bool create = false)
    {
        string root = Path.GetPathRoot(path) ?? string.Empty;
        if (!Path.IsPathFullyQualified(path) || root.Length != 3 || root[1] != ':')
            throw new IOException($"A local drive path is required: {path}");

        var drive = new DriveInfo(root);
        if (drive.DriveType != DriveType.Fixed || !drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
            throw new IOException($"A fixed NTFS drive is required: {path}");

        string current = root;
        RequireAcl(new DirectoryInfo(current), isVolumeRoot: true);
        foreach (string part in path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            var directory = new DirectoryInfo(current);
            if (create && GetAttributes(current) is null)
                directory.Create(CreateDirectorySecurity());
            RequireAcl(directory);
        }
    }

    public static void RequireFile(string path)
    {
        RequireDirectory(Path.GetDirectoryName(path)!);
        RequireAcl(new FileInfo(path));
    }

    public static void SetFileOwner(string path)
    {
        var security = new FileSecurity();
        security.SetOwner(Administrators);
        new FileInfo(path).SetAccessControl(security);
    }

    public static string CreateWorkDirectory(string parent)
    {
        RequireDirectory(parent);
        string path = Path.Combine(parent, $".openperf-{Guid.NewGuid():N}");
        var directory = new DirectoryInfo(path);
        directory.Create(CreateDirectorySecurity());
        RequireAcl(directory);
        return path;
    }

    public static FileAttributes? GetAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static DirectorySecurity CreateDirectorySecurity()
    {
        var security = new DirectorySecurity();
        security.SetOwner(Administrators);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new(SystemAccount, FileSystemRights.FullControl, inheritance, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new(Administrators, FileSystemRights.FullControl, inheritance, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.ReadAndExecute, inheritance, PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    private static void RequireAcl(FileSystemInfo item, bool isVolumeRoot = false)
    {
        FileAttributes? attributes = GetAttributes(item.FullName);
        if (attributes is null || (attributes.Value & FileAttributes.ReparsePoint) != 0 ||
            ((attributes.Value & FileAttributes.Directory) != 0) != (item is DirectoryInfo))
            throw new IOException($"Expected a real file or directory: {item.FullName}");

        const AccessControlSections sections = AccessControlSections.Owner | AccessControlSections.Access;
        FileSystemSecurity security = item is DirectoryInfo directory
            ? directory.GetAccessControl(sections) : ((FileInfo)item).GetAccessControl(sections);
        var descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        if (!IsTrusted(descriptor.Owner) || descriptor.DiscretionaryAcl is not { } acl)
            throw new IOException($"The path is not administrator-controlled: {item.FullName}");

        // A volume can let users create their own top-level directories without giving them access to existing ones.
        const int genericWriteOrAll = 0x50000000;
        const FileSystemRights replaceRights = FileSystemRights.DeleteSubdirectoriesAndFiles |
            FileSystemRights.TakeOwnership | FileSystemRights.ChangePermissions;
        const FileSystemRights writeRights = replaceRights | FileSystemRights.Write |
            FileSystemRights.Delete;
        int unsafeMask = genericWriteOrAll | (int)(isVolumeRoot ? replaceRights : writeRights);
        foreach (GenericAce entry in acl)
        {
            if (entry is QualifiedAce { AceQualifier: AceQualifier.AccessAllowed } ace &&
                (ace.AceFlags & AceFlags.InheritOnly) == 0 && (ace.AccessMask & unsafeMask) != 0 &&
                !IsTrusted(ace.SecurityIdentifier))
                throw new IOException($"The path grants write access to a non-administrator: {item.FullName}");
        }
    }

    private static bool IsTrusted(SecurityIdentifier? sid) =>
        sid == Administrators || sid == SystemAccount || sid == TrustedInstaller;
}
