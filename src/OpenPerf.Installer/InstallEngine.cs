using System.Formats.Tar;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text;
using OpenPerf.Core.Windows;

namespace OpenPerf.Installer;

internal sealed class InstallOptions
{
    public string InstallDir { get; set; } = WindowsShellIntegration.ResolveInitialInstallDirectory();
    public bool CreateDesktopShortcut { get; set; } = true;
    public bool CreateStartMenuShortcuts { get; set; } = true;
    public bool EnableAutostart { get; set; } = true;
    public bool LaunchAfterInstall { get; set; } = true;
    public bool PurgeUserDataOnUninstall { get; set; }
    public bool Silent { get; set; }
    public bool Uninstall { get; set; }
    public string? LanguageOverride { get; set; }
}

internal static class InstallEngine
{
    public const string PayloadResourceName = "OpenPerf.Installer.Payload.tar.br";
    public const string UninstallerResourceName = "OpenPerf.Installer.Uninstaller.exe.br";
    public const string AppIconResourceName = "OpenPerf.Installer.AppIcon.ico";
    public const string UninstallerExeName = "OpenPerf.Uninstall.exe";
    public const string InstallManifestFileName = ".openperf-install-manifest";

    public static string AppVersion
    {
        get
        {
            string? info = typeof(InstallEngine).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                return info;
            }
            return typeof(InstallEngine).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
        }
    }

    public static Stream? OpenEmbeddedIcon() =>
        typeof(InstallEngine).Assembly.GetManifestResourceStream(AppIconResourceName);

    private static Stream? OpenPayload() => typeof(InstallEngine).Assembly.GetManifestResourceStream(PayloadResourceName);

    public static bool HasAvailablePayload()
    {
        using Stream? payload = OpenPayload();
        return payload is not null;
    }

    public static bool IsValidInstallDirectory(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return false;

        try
        {
            string path = rawPath.Trim();
            if (!Path.IsPathFullyQualified(path) || path.Length < 3 || path[1] != ':' ||
                path[2] is not ('\\' or '/') || !IsSafeRelativePath(path[3..].TrimEnd('\\', '/')))
                return false;

            string full = Path.GetFullPath(path);
            string? root = Path.GetPathRoot(full);
            if (string.IsNullOrWhiteSpace(root))
                return false;

            string normalizedFull = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string normalizedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(normalizedFull, normalizedRoot, StringComparison.OrdinalIgnoreCase))
                return false;

            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(normalizedFull, programFiles, StringComparison.OrdinalIgnoreCase) ||
                normalizedFull.StartsWith(windowsDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalizedFull, windowsDir, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            foreach (Environment.SpecialFolder folder in new[] { Environment.SpecialFolder.ProgramFilesX86,
                         Environment.SpecialFolder.CommonApplicationData, Environment.SpecialFolder.UserProfile })
            {
                if (string.Equals(normalizedFull, Environment.GetFolderPath(folder), StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    public static void Install(
        InstallOptions options,
        InstallerStrings strings,
        Action<int, string>? onProgress = null)
    {
        using var operation = new Mutex(false, @"Global\OpenPerf.Installer");
        EnterOperation(operation);
        try
        {
            string installDir = NormalizeInstallDirectory(options.InstallDir, strings);
            string? registered = WindowsShellIntegration.GetRegisteredInstallDirectory();
            if (registered is not null && Directory.Exists(registered) &&
                !string.Equals(installDir, registered, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Uninstall the existing OpenPerf installation before changing its location.");

            WindowsProtectedPaths.RequireDirectory(installDir, create: true);
            string manifestPath = Path.Combine(installDir, InstallManifestFileName);
            var previous = ReadInstallManifest(installDir);
            if (previous is null && Directory.EnumerateFileSystemEntries(installDir).Any())
                throw new IOException($"Select an empty directory or an existing OpenPerf installation: {installDir}");
            previous ??= new(StringComparer.OrdinalIgnoreCase);

            string? oldUninstaller = WindowsShellIntegration.GetRegisteredUninstaller();
            string stage = WindowsProtectedPaths.CreateWorkDirectory(installDir);
            string? newUninstaller = null;
            bool registeredNewUninstaller = false;
            try
            {
                onProgress?.Invoke(15, strings.StepExtracting);
                var installedRelativeFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using Stream payload = OpenPayload() ?? throw new InvalidDataException(strings.MissingPayloadMessage);
                long extractedBytes = ExtractPayload(payload, stage, installedRelativeFiles, percent =>
                    onProgress?.Invoke(15 + (int)Math.Round(percent * 0.65), strings.StepExtracting));

                string bootstrapDirectory = WindowsProtectedPaths.CreateWorkDirectory(
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
                newUninstaller = Path.Combine(bootstrapDirectory, UninstallerExeName);
                using (Stream image = typeof(InstallEngine).Assembly.GetManifestResourceStream(UninstallerResourceName)
                    ?? throw new InvalidDataException("The installer is missing its embedded uninstaller."))
                using (var decompressed = new BrotliStream(image, CompressionMode.Decompress))
                using (var output = new FileStream(newUninstaller, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    decompressed.CopyTo(output);
                    extractedBytes += output.Length;
                }
                WindowsProtectedPaths.SetFileOwner(newUninstaller);
                if (!installedRelativeFiles.Contains("OpenPerf.UI.exe") || !installedRelativeFiles.Contains("OpenPerf.Daemon.exe"))
                    throw new InvalidDataException("The installer payload is missing an OpenPerf executable.");

                foreach (string relative in installedRelativeFiles.Concat(previous))
                {
                    string target = GetContainedPath(installDir, relative);
                    WindowsProtectedPaths.RequireDirectory(Path.GetDirectoryName(target)!, create: true);
                    if (WindowsProtectedPaths.GetAttributes(target) is { } attributes &&
                        (!previous.Contains(relative) || (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0))
                        throw new IOException($"Cannot replace a file outside the previous installation: {target}");
                }

                onProgress?.Invoke(82, strings.StepStoppingProcesses);
                WindowsShellIntegration.StopRunningOpenPerfProcesses(installDir);
                string stagedManifest = Path.Combine(stage, InstallManifestFileName);
                WriteInstallManifest(stagedManifest, previous.Union(installedRelativeFiles, StringComparer.OrdinalIgnoreCase));
                File.Move(stagedManifest, manifestPath, overwrite: true);
                foreach (string relative in installedRelativeFiles)
                {
                    string source = GetContainedPath(stage, relative);
                    WindowsProtectedPaths.SetFileOwner(source);
                    File.Move(source, GetContainedPath(installDir, relative), overwrite: true);
                }
                foreach (string relative in previous.Except(installedRelativeFiles, StringComparer.OrdinalIgnoreCase))
                    RemoveTrackedFile(installDir, relative);
                WriteInstallManifest(stagedManifest, installedRelativeFiles);
                File.Move(stagedManifest, manifestPath, overwrite: true);

                onProgress?.Invoke(88, strings.StepRegistry);
                WindowsShellIntegration.WriteUninstallRegistry(installDir, AppVersion, newUninstaller, extractedBytes);
                registeredNewUninstaller = true;
                if (oldUninstaller is not null)
                    WindowsShellIntegration.RetireUninstaller(oldUninstaller);

                onProgress?.Invoke(92, strings.StepShortcuts);
                CreateShortcuts(installDir, newUninstaller, options, strings);

                onProgress?.Invoke(97, strings.StepAutostart);
                if (!WindowsShellIntegration.ConfigureAutostartTask(options.EnableAutostart,
                        Path.Combine(installDir, "OpenPerf.Daemon.exe")))
                    throw new InvalidOperationException("Could not update the OpenPerf startup task.");

                onProgress?.Invoke(100, strings.InstallSuccessTitle);
            }
            finally
            {
                Directory.Delete(stage, recursive: true);
                if (!registeredNewUninstaller && newUninstaller is not null)
                    WindowsShellIntegration.RetireUninstaller(newUninstaller);
            }
        }
        finally
        {
            operation.ReleaseMutex();
        }
    }

    private static void EnterOperation(Mutex operation)
    {
        try
        {
            if (!operation.WaitOne(0))
                throw new InvalidOperationException("An OpenPerf installation or removal is already in progress.");
        }
        catch (AbandonedMutexException) { }
    }

    [SupportedOSPlatform("windows")]
    public static void Uninstall(
        string installDir,
        bool purgeUserData,
        InstallerStrings strings,
        Action<int, string>? onProgress = null)
    {
        using var operation = new Mutex(false, @"Global\OpenPerf.Installer");
        EnterOperation(operation);
        try
        {
            installDir = NormalizeInstallDirectory(installDir, strings);
            string? registered = WindowsShellIntegration.GetRegisteredInstallDirectory();
            if (!string.Equals(registered, installDir, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The requested directory does not match the registered OpenPerf installation.");
            WindowsProtectedPaths.RequireDirectory(installDir);
            HashSet<string> targets = ReadInstallManifest(installDir)
                ?? throw new IOException("The OpenPerf installation manifest is missing. Restore it before retrying removal.");

            onProgress?.Invoke(10, strings.StepStoppingProcesses);
            WindowsShellIntegration.StopRunningOpenPerfProcesses(installDir);
            onProgress?.Invoke(28, strings.StepCleaningShortcuts);
            if (!WindowsShellIntegration.ConfigureAutostartTask(false, null))
                throw new InvalidOperationException("Could not remove the OpenPerf startup task.");
            RemoveShortcuts();

            onProgress?.Invoke(50, strings.StepRemovingFiles);
            int index = 0;
            foreach (string relative in targets)
            {
                RemoveTrackedFile(installDir, relative);
                onProgress?.Invoke(50 + 45 * ++index / targets.Count, strings.StepRemovingFiles);
            }

            if (purgeUserData)
                WindowsShellIntegration.PurgeCurrentUserData();

            string? uninstaller = WindowsShellIntegration.GetRegisteredUninstaller();
            if (uninstaller is not null)
                WindowsShellIntegration.RetireUninstaller(uninstaller);
            RemoveTrackedFile(installDir, InstallManifestFileName);
            DeleteDirectoryIfEmpty(installDir);
            WindowsShellIntegration.RemoveUninstallRegistry();
            onProgress?.Invoke(100, strings.UninstallSuccessTitle);
        }
        finally
        {
            operation.ReleaseMutex();
        }
    }

    private static string NormalizeInstallDirectory(string path, InstallerStrings strings)
    {
        if (!IsValidInstallDirectory(path))
            throw new InvalidOperationException(strings.InvalidDirectoryMessage);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()).TrimEnd('\\', '/'));
    }

    private static bool IsSafeRelativePath(string relative)
    {
        foreach (string part in relative.Split(['\\', '/']))
        {
            if (part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return false;

            string stem = part.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
            if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
                (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                    stem.StartsWith("LPT", StringComparison.Ordinal)) && "0123456789¹²³".Contains(stem[3])))
                return false;
        }
        return true;
    }

    private static string GetContainedPath(string root, string relative)
    {
        if (!IsSafeRelativePath(relative))
            throw new InvalidDataException($"Invalid relative path: {relative}");
        string path = Path.GetFullPath(Path.Combine(root, relative));
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Path outside the installation directory: {relative}");
        return path;
    }

    private static long ExtractPayload(
        Stream payload,
        string stage,
        HashSet<string> trackedFiles,
        Action<int> onPercent)
    {
        using var decompressed = new BrotliStream(payload, CompressionMode.Decompress, leaveOpen: true);
        using var archive = new TarReader(decompressed, leaveOpen: true);
        long totalBytes = 0;
        while (archive.GetNextEntry() is { } entry)
        {
            bool directory = entry.EntryType == TarEntryType.Directory;
            string relative = (directory ? entry.Name.TrimEnd('/') : entry.Name).Replace('/', '\\');
            string destination = GetContainedPath(stage, relative);
            if (directory)
            {
                Directory.CreateDirectory(destination);
            }
            else
            {
                if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) ||
                    relative.Equals(InstallManifestFileName, StringComparison.OrdinalIgnoreCase) ||
                    relative.Equals(UninstallerExeName, StringComparison.OrdinalIgnoreCase) ||
                    !trackedFiles.Add(relative))
                    throw new InvalidDataException($"Unexpected or duplicate payload entry: {relative}");

                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                entry.DataStream?.CopyTo(output);
                if (output.Length != entry.Length)
                    throw new InvalidDataException($"Incomplete payload entry: {relative}");
                totalBytes += output.Length;
            }
            onPercent((int)(payload.Position * 100.0 / payload.Length));
        }
        return totalBytes;
    }

    [SupportedOSPlatform("windows")]
    private static HashSet<string>? ReadInstallManifest(string installDir)
    {
        string path = Path.Combine(installDir, InstallManifestFileName);
        if (WindowsProtectedPaths.GetAttributes(path) is null)
            return null;
        WindowsProtectedPaths.RequireFile(path);

        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in File.ReadLines(path, Encoding.UTF8))
        {
            if (line.Equals(InstallManifestFileName, StringComparison.OrdinalIgnoreCase))
                continue; // Older installers included the manifest itself.
            string relative = line.Replace('/', '\\');
            _ = GetContainedPath(installDir, relative);
            files.Add(relative);
        }
        if (!files.Contains("OpenPerf.UI.exe") || !files.Contains("OpenPerf.Daemon.exe"))
            throw new InvalidDataException("The OpenPerf installation manifest is incomplete.");
        return files;
    }

    [SupportedOSPlatform("windows")]
    private static void WriteInstallManifest(string path, IEnumerable<string> files)
    {
        File.WriteAllLines(path, files.Order(StringComparer.OrdinalIgnoreCase), Encoding.UTF8);
        WindowsProtectedPaths.SetFileOwner(path);
    }

    private static readonly string[] UninstallLinkNames =
        ["Uninstall OpenPerf.lnk", "\u5378\u8f7d OpenPerf.lnk", "OpenPerf \u3092\u30a2\u30f3\u30a4\u30f3\u30b9\u30c8\u30fc\u30eb.lnk"];

    private static void CreateShortcuts(string installDir, string uninstaller, InstallOptions options, InstallerStrings strings)
    {
        string uiExe = Path.Combine(installDir, "OpenPerf.UI.exe");
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
        if (!string.IsNullOrEmpty(desktop))
        {
            using var pinned = new WindowsShellIntegration.PinnedDirectory(desktop);
            string link = Path.Combine(desktop, "OpenPerf.lnk");
            if (options.CreateDesktopShortcut)
            {
                if (!WindowsShellIntegration.CreateShortcut(link, uiExe, installDir, strings.ShortcutDescription, iconPath: uiExe))
                    throw new IOException($"Could not create the shortcut: {link}");
            }
            else
            {
                File.Delete(link);
            }
        }

        string programs = Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);
        if (string.IsNullOrEmpty(programs))
            return;
        using var pinnedPrograms = new WindowsShellIntegration.PinnedDirectory(programs);
        string folder = Path.Combine(programs, "OpenPerf");
        if (!options.CreateStartMenuShortcuts)
        {
            RemoveStartMenuShortcuts(folder);
            return;
        }

        Directory.CreateDirectory(folder);
        using var pinnedFolder = new WindowsShellIntegration.PinnedDirectory(folder);
        string uninstallLinkName = $"{strings.StartMenuUninstallName}.lnk";
        if (!WindowsShellIntegration.CreateShortcut(Path.Combine(folder, "OpenPerf.lnk"),
                uiExe, installDir, strings.ShortcutDescription, iconPath: uiExe) ||
            !WindowsShellIntegration.CreateShortcut(Path.Combine(folder, uninstallLinkName),
                uninstaller, installDir, strings.UninstallTitle, arguments: "--uninstall", iconPath: uninstaller))
            throw new IOException($"Could not create the Start menu shortcuts: {folder}");
        foreach (string name in UninstallLinkNames)
        {
            if (!name.Equals(uninstallLinkName, StringComparison.OrdinalIgnoreCase))
                File.Delete(Path.Combine(folder, name));
        }
    }

    private static void RemoveShortcuts()
    {
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
        if (!string.IsNullOrEmpty(desktop))
        {
            using var pinned = new WindowsShellIntegration.PinnedDirectory(desktop);
            File.Delete(Path.Combine(desktop, "OpenPerf.lnk"));
        }

        string programs = Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);
        if (!string.IsNullOrEmpty(programs))
            RemoveStartMenuShortcuts(Path.Combine(programs, "OpenPerf"));
    }

    private static void RemoveStartMenuShortcuts(string folder)
    {
        if (!Directory.Exists(folder))
            return;
        using (new WindowsShellIntegration.PinnedDirectory(folder))
        {
            File.Delete(Path.Combine(folder, "OpenPerf.lnk"));
            foreach (string name in UninstallLinkNames)
                File.Delete(Path.Combine(folder, name));
            if (Directory.EnumerateFileSystemEntries(folder).Any())
                return;
        }
        Directory.Delete(folder);
    }

    [SupportedOSPlatform("windows")]
    private static void RemoveTrackedFile(string root, string relative)
    {
        string path = GetContainedPath(root, relative);
        string directory = Path.GetDirectoryName(path)!;
        if (WindowsProtectedPaths.GetAttributes(directory) is null)
            return;
        WindowsProtectedPaths.RequireDirectory(directory);
        if (WindowsProtectedPaths.GetAttributes(path) is { } attributes)
        {
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException($"Expected an installed file: {path}");
            File.Delete(path);
        }
        while (!directory.Equals(root, StringComparison.OrdinalIgnoreCase) && DeleteDirectoryIfEmpty(directory))
            directory = Path.GetDirectoryName(directory)!;
    }

    private static bool DeleteDirectoryIfEmpty(string directory)
    {
        if (Directory.EnumerateFileSystemEntries(directory).Any())
            return false;
        Directory.Delete(directory);
        return true;
    }
}
