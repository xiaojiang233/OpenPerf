using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace OpenPerf.Installer;

internal static partial class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine(InstallerStrings.For(InstallerStrings.ResolveLocale(null)).WindowsOnlyMessage);
            return 1;
        }

        InstallOptions options;
        try
        {
            options = ParseArgs(args);
        }
        catch (ArgumentException ex)
        {
            if (args.Any(IsSilentArgument))
                Console.Error.WriteLine(ex.Message);
            else
                _ = MessageBoxW(0, ex.Message, "OpenPerf", 0x00000010);
            return 2;
        }

        InstallerStrings strings = InstallerStrings.For(InstallerStrings.ResolveLocale(options.LanguageOverride));
        if (!options.Uninstall && !InstallEngine.HasAvailablePayload())
        {
            if (options.Silent)
                Console.Error.WriteLine(strings.MissingPayloadMessage);
            else
                _ = MessageBoxW(0, strings.MissingPayloadMessage, strings.ErrorTitle, 0x00000010);
            return 2;
        }

        if (options.Silent)
            return RunSilent(options, strings);

        var window = new InstallerWindow(options, strings, startInUninstallMode: options.Uninstall);
        int code = window.RunModal();
        if (code == 0 && !options.Uninstall && options.LaunchAfterInstall)
            WindowsShellIntegration.TryLaunchInstalledApp(options.InstallDir);
        return code;
    }

    [SupportedOSPlatform("windows")]
    private static int RunSilent(InstallOptions options, InstallerStrings strings)
    {
        try
        {
            if (options.Uninstall)
            {
                InstallEngine.Uninstall(options.InstallDir, options.PurgeUserDataOnUninstall, strings);
            }
            else
            {
                InstallEngine.Install(options, strings);
                if (options.LaunchAfterInstall)
                    WindowsShellIntegration.TryLaunchInstalledApp(options.InstallDir);
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static InstallOptions ParseArgs(string[] args)
    {
        var opts = new InstallOptions
        {
            Silent = args.Any(IsSilentArgument),
            Uninstall = string.Equals(Path.GetFileName(Environment.ProcessPath), InstallEngine.UninstallerExeName,
                StringComparison.OrdinalIgnoreCase)
        };
        opts.LaunchAfterInstall = !opts.Silent;
        bool explicitDirectory = false;
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (IsSilentArgument(arg))
                continue;
            if (arg.Equals("--uninstall", StringComparison.OrdinalIgnoreCase) ||
                     arg.Equals("/UNINSTALL", StringComparison.OrdinalIgnoreCase))
            {
                opts.Uninstall = true;
            }
            else if (arg.Equals("--purge-data", StringComparison.OrdinalIgnoreCase))
            {
                opts.PurgeUserDataOnUninstall = true;
            }
            else if (arg.Equals("--autostart", StringComparison.OrdinalIgnoreCase))
            {
                opts.EnableAutostart = true;
            }
            else if (arg.Equals("--no-autostart", StringComparison.OrdinalIgnoreCase))
            {
                opts.EnableAutostart = false;
            }
            else if (arg.Equals("--desktop-shortcut", StringComparison.OrdinalIgnoreCase))
            {
                opts.CreateDesktopShortcut = true;
            }
            else if (arg.Equals("--no-desktop-shortcut", StringComparison.OrdinalIgnoreCase))
            {
                opts.CreateDesktopShortcut = false;
            }
            else if (arg.Equals("--start-menu", StringComparison.OrdinalIgnoreCase))
            {
                opts.CreateStartMenuShortcuts = true;
            }
            else if (arg.Equals("--no-start-menu", StringComparison.OrdinalIgnoreCase))
            {
                opts.CreateStartMenuShortcuts = false;
            }
            else if (arg.Equals("--launch", StringComparison.OrdinalIgnoreCase))
            {
                opts.LaunchAfterInstall = true;
            }
            else if (arg.Equals("--no-launch", StringComparison.OrdinalIgnoreCase))
            {
                opts.LaunchAfterInstall = false;
            }
            else if ((arg.Equals("--dir", StringComparison.OrdinalIgnoreCase) ||
                      arg.Equals("--install-dir", StringComparison.OrdinalIgnoreCase)))
            {
                opts.InstallDir = TakeValue(args, ref i);
                explicitDirectory = true;
            }
            else if (arg.StartsWith("/D=", StringComparison.OrdinalIgnoreCase))
            {
                opts.InstallDir = arg[3..].Trim('"');
                explicitDirectory = true;
            }
            else if (arg.StartsWith("--dir=", StringComparison.OrdinalIgnoreCase))
            {
                opts.InstallDir = arg["--dir=".Length..].Trim('"');
                explicitDirectory = true;
            }
            else if (arg.StartsWith("--install-dir=", StringComparison.OrdinalIgnoreCase))
            {
                opts.InstallDir = arg["--install-dir=".Length..].Trim('"');
                explicitDirectory = true;
            }
            else if (arg.Equals("--lang", StringComparison.OrdinalIgnoreCase))
            {
                opts.LanguageOverride = TakeValue(args, ref i);
            }
            else if (arg.StartsWith("--lang=", StringComparison.OrdinalIgnoreCase))
            {
                opts.LanguageOverride = arg["--lang=".Length..];
                if (string.IsNullOrWhiteSpace(opts.LanguageOverride))
                    throw new ArgumentException("Missing value for --lang.");
            }
            else
            {
                throw new ArgumentException($"Unknown option: {arg}");
            }
        }

        if (explicitDirectory && !InstallEngine.IsValidInstallDirectory(opts.InstallDir))
            throw new ArgumentException("The supplied installation directory is invalid.");
        if (opts.PurgeUserDataOnUninstall && !opts.Uninstall)
            throw new ArgumentException("--purge-data requires --uninstall.");

        return opts;
    }

    private static bool IsSilentArgument(string arg) =>
        arg.Equals("--silent", StringComparison.OrdinalIgnoreCase) ||
        arg.Equals("/S", StringComparison.OrdinalIgnoreCase) ||
        arg.Equals("/VERYSILENT", StringComparison.OrdinalIgnoreCase);

    private static string TakeValue(string[] args, ref int index)
    {
        string option = args[index];
        if (index + 1 >= args.Length || string.IsNullOrWhiteSpace(args[index + 1]) ||
            args[index + 1].StartsWith('-') || args[index + 1].StartsWith('/'))
            throw new ArgumentException($"Missing value for {option}.");
        return args[++index];
    }

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBoxW(nint hWnd, string lpText, string lpCaption, uint uType);
}
