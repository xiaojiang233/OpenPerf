using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.ComponentModel;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using OpenPerf.Core.Windows;

namespace OpenPerf.Installer;

internal static unsafe partial class WindowsShellIntegration
{
    public const string UninstallRegistrySubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\OpenPerf";
    private const string DaemonPipeName = "openperf.v1";
    private const string UiControlPipeName = "openperf.ui.control.v1";

    private static readonly Guid ClsidShellLink = new("00021401-0000-0000-C000-000000000046");
    private static readonly Guid IidIShellLinkW = new("000214F9-0000-0000-C000-000000000046");
    private static readonly Guid IidIPersistFile = new("0000010B-0000-0000-C000-000000000046");

    private static readonly Guid ClsidFileOpenDialog = new("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7");
    private static readonly Guid IidIFileOpenDialog = new("D57C7288-D4AD-4768-BE02-9D969532D960");
    private static readonly Guid IidIShellItem = new("43826D1E-E718-42EE-BC55-A1E261C37BFE");

    private const uint ClsctxInprocServer = 0x1;
    private const uint CoinitApartmentThreaded = 0x2;

    private const uint FosPickFolders = 0x00000020;
    private const uint FosForceFileSystem = 0x00000040;
    private const uint FosPathMustExist = 0x00000800;
    private const uint SigdnFileSysPath = 0x80058000;

    public static string DefaultInstallDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "OpenPerf");

    public static string ResolveInitialInstallDirectory() => GetRegisteredInstallDirectory() ?? DefaultInstallDirectory;

    public static string? GetRegisteredInstallDirectory()
    {
        if (!OperatingSystem.IsWindows())
            return null;
        using RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using RegistryKey? key = hklm.OpenSubKey(UninstallRegistrySubKey);
        return key?.GetValue("InstallLocation") is string existing && !string.IsNullOrWhiteSpace(existing)
            ? existing.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : null;
    }

    public static string? GetRegisteredUninstaller()
    {
        if (!OperatingSystem.IsWindows())
            return null;
        using RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using RegistryKey? key = hklm.OpenSubKey(UninstallRegistrySubKey);
        return key?.GetValue("OpenPerfBootstrapPath") as string;
    }

    [SupportedOSPlatform("windows")]
    public static void RetireUninstaller(string executable)
    {
        string directory = Path.GetDirectoryName(executable)!;
        string name = Path.GetFileName(directory);
        if (!Path.GetFileName(executable).Equals(InstallEngine.UninstallerExeName, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetDirectoryName(directory), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                StringComparison.OrdinalIgnoreCase) ||
            !name.StartsWith(".openperf-", StringComparison.Ordinal) || !Guid.TryParseExact(name[10..], "N", out _))
            throw new IOException($"Invalid registered uninstaller path: {executable}");

        if (WindowsProtectedPaths.GetAttributes(directory) is null)
            return;
        WindowsProtectedPaths.RequireDirectory(directory);
        if (WindowsProtectedPaths.GetAttributes(executable) is not null)
        {
            WindowsProtectedPaths.RequireFile(executable);
            try { File.Delete(executable); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ScheduleSelfDelete(executable);
                return;
            }
        }
        Directory.Delete(directory);
    }

    public static void StopRunningOpenPerfProcesses(string installDir)
    {
        foreach (string name in new[] { "OpenPerf.UI", "OpenPerf.Daemon" })
        {
            string executable = Path.Combine(installDir, name + ".exe");
            Process[] processes = Process.GetProcessesByName(name);
            try
            {
                var matching = processes.Where(process => IsInstalledProcess(process, executable)).ToArray();
                if (matching.Length == 0)
                    continue;

                if (name == "OpenPerf.UI")
                    TrySendPipeLine(UiControlPipeName, matching, "quit\n"u8.ToArray());
                else
                    TrySendPipeLine(DaemonPipeName, matching, "{\"command\":\"shutdown\",\"protocolVersion\":1}\n"u8.ToArray());

                foreach (Process process in matching)
                {
                    if (process.WaitForExit(3500))
                        continue;
                    if (process.CloseMainWindow() && process.WaitForExit(800))
                        continue;
                    try { process.Kill(); }
                    catch (InvalidOperationException) when (process.HasExited) { }
                    if (!process.WaitForExit(2000))
                        throw new IOException($"Could not stop the running application: {executable}");
                }
            }
            finally
            {
                foreach (Process process in processes)
                    process.Dispose();
            }
        }
    }

    private static bool IsInstalledProcess(Process process, string executable)
    {
        try
        {
            _ = process.SafeHandle; // Keep the process identity stable while checking its image and waiting for exit.
            return !process.HasExited &&
                string.Equals(process.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase);
        }
        catch (InvalidOperationException) { return false; }
        catch (Win32Exception) { return false; }
    }

    private static void TrySendPipeLine(string pipeName, Process[] expectedProcesses, byte[] utf8Line)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.Out,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            pipe.ConnectAsync(timeout.Token).GetAwaiter().GetResult();
            if (GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid) == 0 ||
                !expectedProcesses.Any(process => process.Id == pid))
                return;
            pipe.WriteAsync(utf8Line.AsMemory(), timeout.Token).AsTask().GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException) { }
    }

    public static bool ConfigureAutostartTask(bool enabled, string? daemonExePath) =>
        WindowsLogonTask.SetEnabled(enabled, daemonExePath);

    [SupportedOSPlatform("windows")]
    public static void PurgeCurrentUserData()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(localAppData))
            throw new IOException("The current user's LocalAppData folder could not be located.");
        string path = Path.Combine(localAppData, "OpenPerf");
        if (WindowsProtectedPaths.GetAttributes(path) is null)
            return;

        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        if (GetTokenInformation(identity.AccessToken, 19, out nint linkedToken, IntPtr.Size, out _) == 0)
            throw new IOException("Purging the current user's data requires their standard Windows token.",
                new Win32Exception(Marshal.GetLastPInvokeError()));
        using var userToken = new SafeAccessTokenHandle(linkedToken);
        WindowsIdentity.RunImpersonated(userToken, () =>
        {
            if (WindowsProtectedPaths.GetAttributes(path) is { } attributes &&
                (attributes & FileAttributes.ReparsePoint) == 0)
                Directory.Delete(path, recursive: true);
            else
                throw new IOException($"Expected a real OpenPerf user data directory: {path}");
        });
    }

    public static void WriteUninstallRegistry(string installDir, string version, string uninstallerPath, long totalBytes)
    {
        if (!OperatingSystem.IsWindows())
            return;

        string uiExe = Path.Combine(installDir, "OpenPerf.UI.exe");
        int estimatedKb = (int)Math.Clamp(totalBytes / 1024, 1024, int.MaxValue);

        using RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using RegistryKey key = hklm.CreateSubKey(UninstallRegistrySubKey, writable: true);
        key.SetValue("DisplayName", "OpenPerf", RegistryValueKind.String);
        key.SetValue("DisplayVersion", version, RegistryValueKind.String);
        key.SetValue("Publisher", "OpenPerf Contributors", RegistryValueKind.String);
        key.SetValue("DisplayIcon", $"\"{uiExe}\",0", RegistryValueKind.String);
        key.SetValue("InstallLocation", installDir, RegistryValueKind.String);
        key.SetValue("OpenPerfBootstrapPath", uninstallerPath, RegistryValueKind.String);
        key.SetValue("UninstallString", $"\"{uninstallerPath}\" --uninstall", RegistryValueKind.String);
        key.SetValue("QuietUninstallString", $"\"{uninstallerPath}\" --uninstall --silent", RegistryValueKind.String);
        key.SetValue("URLInfoAbout", "https://github.com/xiaojiang233/OpenPerf", RegistryValueKind.String);
        key.SetValue("URLUpdateInfo", "https://github.com/xiaojiang233/OpenPerf/releases", RegistryValueKind.String);
        key.SetValue("EstimatedSize", estimatedKb, RegistryValueKind.DWord);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    public static void RemoveUninstallRegistry()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        hklm.DeleteSubKeyTree(UninstallRegistrySubKey, throwOnMissingSubKey: false);
    }

    public static bool CreateShortcut(
        string shortcutPath,
        string targetPath,
        string workingDirectory,
        string description,
        string? arguments = null,
        string? iconPath = null)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        int initHr = CoInitializeEx(0, CoinitApartmentThreaded);
        if (initHr < 0)
            return false;

        string? stage = null;
        bool uninit = initHr is 0 or 1;
        nint shellLink = 0;
        nint persistFile = 0;
        try
        {
            Guid clsid = ClsidShellLink;
            Guid iidLink = IidIShellLinkW;
            int hr = CoCreateInstance(in clsid, 0, ClsctxInprocServer, in iidLink, out shellLink);
            if (hr < 0 || shellLink == 0)
                return false;

            nint* vtbl = *(nint**)shellLink;

            fixed (char* pTarget = targetPath)
                if (((delegate* unmanaged[Stdcall]<nint, char*, int>)vtbl[20])(shellLink, pTarget) < 0)
                    return false;

            fixed (char* pWorkDir = workingDirectory)
                _ = ((delegate* unmanaged[Stdcall]<nint, char*, int>)vtbl[9])(shellLink, pWorkDir);

            fixed (char* pDesc = description)
                _ = ((delegate* unmanaged[Stdcall]<nint, char*, int>)vtbl[7])(shellLink, pDesc);

            if (!string.IsNullOrEmpty(arguments))
            {
                fixed (char* pArgs = arguments)
                    if (((delegate* unmanaged[Stdcall]<nint, char*, int>)vtbl[11])(shellLink, pArgs) < 0)
                        return false;
            }

            if (!string.IsNullOrEmpty(iconPath))
            {
                fixed (char* pIcon = iconPath)
                    _ = ((delegate* unmanaged[Stdcall]<nint, char*, int, int>)vtbl[17])(shellLink, pIcon, 0);
            }

            Guid iidPersist = IidIPersistFile;
            hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)vtbl[0])(shellLink, &iidPersist, &persistFile);
            if (hr < 0 || persistFile == 0)
                return false;

            nint* pfVtbl = *(nint**)persistFile;
            stage = WindowsProtectedPaths.CreateWorkDirectory(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
            string stagedLink = Path.Combine(stage, "OpenPerf.lnk");
            fixed (char* pSave = stagedLink)
                hr = ((delegate* unmanaged[Stdcall]<nint, char*, int, int>)pfVtbl[6])(persistFile, pSave, 1);

            return hr >= 0 && MoveFileExW(stagedLink, shortcutPath, 1) != 0; // Same-volume replacement.
        }
        finally
        {
            ReleaseCom(persistFile);
            ReleaseCom(shellLink);
            if (uninit)
                CoUninitialize();
            if (stage is not null)
            {
                File.Delete(Path.Combine(stage, "OpenPerf.lnk"));
                Directory.Delete(stage);
            }
        }
    }

    public static string? BrowseForFolder(nint ownerHwnd, string title, string initialPath)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        int initHr = CoInitializeEx(0, CoinitApartmentThreaded);
        if (initHr < 0)
            return null;
        bool uninit = initHr is 0 or 1;
        nint dialog = 0;
        nint folderItem = 0;
        nint resultItem = 0;
        try
        {
            Guid clsid = ClsidFileOpenDialog;
            Guid iidDialog = IidIFileOpenDialog;
            int hr = CoCreateInstance(in clsid, 0, ClsctxInprocServer, in iidDialog, out dialog);
            if (hr < 0 || dialog == 0)
                return null;

            nint* vtbl = *(nint**)dialog;
            uint options = 0;
            if (((delegate* unmanaged[Stdcall]<nint, uint*, int>)vtbl[10])(dialog, &options) < 0 ||
                ((delegate* unmanaged[Stdcall]<nint, uint, int>)vtbl[9])(dialog, options | FosPickFolders | FosForceFileSystem | FosPathMustExist) < 0)
                return null;

            fixed (char* pTitle = title)
                _ = ((delegate* unmanaged[Stdcall]<nint, char*, int>)vtbl[17])(dialog, pTitle);

            if (!string.IsNullOrWhiteSpace(initialPath) && Directory.Exists(initialPath))
            {
                Guid iidItem = IidIShellItem;
                if (SHCreateItemFromParsingName(initialPath, 0, in iidItem, out folderItem) >= 0 && folderItem != 0)
                    _ = ((delegate* unmanaged[Stdcall]<nint, nint, int>)vtbl[12])(dialog, folderItem);
            }

            hr = ((delegate* unmanaged[Stdcall]<nint, nint, int>)vtbl[3])(dialog, ownerHwnd);
            if (hr < 0)
                return null;

            hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)vtbl[20])(dialog, &resultItem);
            if (hr < 0 || resultItem == 0)
                return null;

            nint* itemVtbl = *(nint**)resultItem;
            char* pathPtr = null;
            hr = ((delegate* unmanaged[Stdcall]<nint, uint, char**, int>)itemVtbl[5])(resultItem, SigdnFileSysPath, &pathPtr);
            try
            {
                return hr >= 0 && pathPtr is not null ? Marshal.PtrToStringUni((nint)pathPtr) : null;
            }
            finally
            {
                CoTaskMemFree((nint)pathPtr);
            }
        }
        finally
        {
            ReleaseCom(resultItem);
            ReleaseCom(folderItem);
            ReleaseCom(dialog);
            if (uninit)
                CoUninitialize();
        }
    }

    public static void TryLaunchInstalledApp(string installDir)
    {
        string uiPath = Path.Combine(installDir, "OpenPerf.UI.exe");
        if (!File.Exists(uiPath))
            return;

        try
        {
            var psi = new ProcessStartInfo(uiPath)
            {
                UseShellExecute = true,
                WorkingDirectory = installDir
            };
            using Process? proc = Process.Start(psi);
        }
        catch { }
    }

    private static void ScheduleSelfDelete(string executablePath)
    {
        const uint delayUntilReboot = 4;
        if (MoveFileExW(executablePath, null, delayUntilReboot) == 0 ||
            MoveFileExW(Path.GetDirectoryName(executablePath)!, null, delayUntilReboot) == 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not schedule cleanup of the uninstaller.");
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial int MoveFileExW(string existingPath, string? newPath, uint flags);

    [LibraryImport("kernel32.dll")]
    private static partial int GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static partial int GetTokenInformation(SafeAccessTokenHandle token, int informationClass,
        out nint information, int length, out int returnLength);

    public sealed class PinnedDirectory : IDisposable
    {
        private readonly List<SafeFileHandle> _handles = [];

        public PinnedDirectory(string directory)
        {
            const uint directoryFlags = 0x02200000; // BACKUP_SEMANTICS | OPEN_REPARSE_POINT
            string full = Path.GetFullPath(directory);
            string current = Path.GetPathRoot(full)!;
            try
            {
                foreach (string component in full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
                {
                    current = Path.Combine(current, component);
                    SafeFileHandle handle = CreateFileW(current, 0x80, 1, 0, 3, directoryFlags, 0);
                    _handles.Add(handle);
                    if (handle.IsInvalid)
                        throw new Win32Exception(Marshal.GetLastPInvokeError(), $"Could not open the folder: {current}");
                    if ((File.GetAttributes(current) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                        throw new IOException($"Expected a real folder: {current}");
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            foreach (SafeFileHandle handle in _handles)
                handle.Dispose();
            _handles.Clear();
        }
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFileW(string path, uint access, uint share, nint security,
        uint disposition, uint flags, nint template);

    private static void ReleaseCom(nint comPtr)
    {
        if (comPtr == 0)
            return;
        nint* vtbl = *(nint**)comPtr;
        _ = ((delegate* unmanaged[Stdcall]<nint, uint>)vtbl[2])(comPtr);
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint pvReserved, uint dwCoInit);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid rclsid, nint pUnkOuter, uint dwClsContext, in Guid riid, out nint ppv);

    [LibraryImport("ole32.dll")]
    private static partial void CoTaskMemFree(nint pv);

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHCreateItemFromParsingName(string pszPath, nint pbc, in Guid riid, out nint ppv);
}
