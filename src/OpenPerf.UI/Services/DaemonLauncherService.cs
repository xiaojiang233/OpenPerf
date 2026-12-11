using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using OpenPerf.Core.Ipc;

namespace OpenPerf.UI.Services;

/// <summary>Manages UI single-instance locking, silent OpenPerf.Daemon auto-launch, and Tray <-> UI control channel.</summary>
public static partial class DaemonLauncherService
{
    public static Mutex? AcquireSingleInstanceOrActivateExisting(string[]? args = null)
    {
        var mutex = new Mutex(initiallyOwned: true, IpcEndpoint.UiSingleInstanceMutexName, out bool createdNew);
        if (createdNew)
            return mutex;

        mutex.Dispose();
        if (TryExtractOpenReportArg(args, out Guid reportId))
            TryOpenReportInMainUi(reportId);
        else
            TrySendUiCommand("activate");
        return null;
    }

    public static bool TryOpenReportInMainUi(Guid reportId) =>
        reportId != Guid.Empty && TrySendUiCommand($"open-report:{reportId:D}");

    private static bool TryExtractOpenReportArg(string[]? args, out Guid reportId)
    {
        reportId = Guid.Empty;
        if (args is null || args.Length == 0)
            return false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg.Equals("--open-report", StringComparison.OrdinalIgnoreCase) &&
                i + 1 < args.Length &&
                Guid.TryParse(args[i + 1], out reportId) &&
                reportId != Guid.Empty)
            {
                return true;
            }
            const string Prefix = "--open-report=";
            if (arg.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParse(arg.AsSpan(Prefix.Length), out reportId) &&
                reportId != Guid.Empty)
            {
                return true;
            }
        }
        return false;
    }

    public static void EnsureDaemonRunning()
    {
        if (IsDaemonListening())
            return;

        string? daemonPath = ResolveDaemonExecutablePath();
        if (daemonPath is null)
            return;

        try
        {
            var start = new ProcessStartInfo(daemonPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(daemonPath) ?? AppContext.BaseDirectory
            };
            using Process? process = Process.Start(start);
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 740 && OperatingSystem.IsWindows())
        {
            try
            {
                var elevated = new ProcessStartInfo(daemonPath)
                {
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    WorkingDirectory = Path.GetDirectoryName(daemonPath) ?? AppContext.BaseDirectory
                };
                using Process? process = Process.Start(elevated);
            }
            catch { }
        }
        catch { }
    }

    public static string? ResolveDaemonExecutablePath()
    {
        string exeName = OperatingSystem.IsWindows() ? "OpenPerf.Daemon.exe" : "OpenPerf.Daemon";
        string adjacent = Path.Combine(AppContext.BaseDirectory, exeName);
        if (File.Exists(adjacent))
            return adjacent;

        string rid = OperatingSystem.IsWindows() ? "win-x64"
            : OperatingSystem.IsMacOS() ? "osx-arm64" : "linux-x64";

        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        for (int depth = 0; depth < 7 && dir is not null; depth++, dir = dir.Parent)
        {
            foreach (string cfg in new[] { "Release", "Debug" })
            {
                string[] candidates =
                [
                    Path.Combine(dir.FullName, "src", "OpenPerf.Daemon", "bin", cfg, "net10.0", rid, "publish", exeName),
                    Path.Combine(dir.FullName, "src", "OpenPerf.Daemon", "bin", cfg, "net10.0", rid, exeName),
                    Path.Combine(dir.FullName, "src", "OpenPerf.Daemon", "bin", cfg, "net10.0", exeName)
                ];
                foreach (string c in candidates)
                {
                    if (File.Exists(c))
                        return c;
                }
            }
        }
        return null;
    }

    public static bool IsDaemonListening()
    {
        if (OperatingSystem.IsWindows())
            return WaitNamedPipeW($@"\\.\pipe\{IpcEndpoint.WindowsPipeName}", 1) != 0;

        if (!File.Exists(IpcEndpoint.UnixSocketPath))
            return false;
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Connect(new UnixDomainSocketEndPoint(IpcEndpoint.UnixSocketPath));
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void BringWindowToFront(nint hwnd)
    {
        if (!OperatingSystem.IsWindows() || hwnd == 0)
            return;

        if (IsIconic(hwnd) != 0)
            _ = ShowWindow(hwnd, 9); // SW_RESTORE
        else
            _ = ShowWindow(hwnd, 5); // SW_SHOW

        _ = SetForegroundWindow(hwnd);
    }

    public static bool TrySendUiCommand(string command)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", IpcEndpoint.UiControlPipeName,
                PipeDirection.Out, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            pipe.Connect(1200);
            byte[] payload = Encoding.UTF8.GetBytes(command + "\n");
            pipe.Write(payload, 0, payload.Length);
            pipe.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int WaitNamedPipeW(string lpNamedPipeName, uint nTimeOut);

    [LibraryImport("user32.dll")]
    private static partial int IsIconic(nint hwnd);

    [LibraryImport("user32.dll")]
    private static partial int ShowWindow(nint hwnd, int nCmdShow);

    [LibraryImport("user32.dll")]
    private static partial int SetForegroundWindow(nint hwnd);
}

/// <summary>Listens for tray/single-instance activation and graceful exit commands sent from OpenPerf.Daemon.</summary>
public sealed class UiControlPipeHost : IDisposable
{
    private readonly Action _onActivate;
    private readonly Action _onQuit;
    private readonly Action<Guid>? _onOpenReport;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _listenTask;

    public UiControlPipeHost(Action onActivate, Action onQuit, Action<Guid>? onOpenReport = null)
    {
        _onActivate = onActivate;
        _onQuit = onQuit;
        _onOpenReport = onOpenReport;
        _listenTask = Task.Run(() => ListenLoopAsync(_cts.Token));
    }

    private async Task ListenLoopAsync(CancellationToken stop)
    {
        if (!OperatingSystem.IsWindows())
            return;

        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(
                    IpcEndpoint.UiControlPipeName,
                    PipeDirection.In,
                    4,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await server.WaitForConnectionAsync(stop).ConfigureAwait(false);
                using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
                string? raw = await reader.ReadLineAsync(stop).ConfigureAwait(false);
                string command = raw?.Trim() ?? string.Empty;
                if (string.Equals(command, "activate", StringComparison.OrdinalIgnoreCase))
                    _onActivate();
                else if (string.Equals(command, "quit", StringComparison.OrdinalIgnoreCase))
                    _onQuit();
                else if (command.StartsWith("open-report:", StringComparison.OrdinalIgnoreCase) &&
                         Guid.TryParse(command.AsSpan("open-report:".Length), out Guid reportId) &&
                         reportId != Guid.Empty)
                {
                    if (_onOpenReport is not null)
                        _onOpenReport(reportId);
                    else
                        _onActivate();
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                try { await Task.Delay(150, stop).ConfigureAwait(false); }
                catch { break; }
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listenTask.Wait(TimeSpan.FromMilliseconds(400)); }
        catch { }
        _cts.Dispose();
    }
}
