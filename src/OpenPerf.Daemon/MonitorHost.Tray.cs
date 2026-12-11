#if OPENPERF_WINDOWS
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using OpenPerf.Core.Ipc;
using OpenPerf.Core.Localization;
using OpenPerf.Platform.Windows;

namespace OpenPerf.Daemon;

internal sealed partial class MonitorHost
{
    private WindowsTrayIcon? _tray;

    partial void StartTray()
    {
        _tray = new WindowsTrayIcon(
            GetTrayMenuState,
            ShowOrActivateUiAsync,
            ToggleOverlayFromTray,
            ShutdownAllFromTray);
        _tray.Start();
    }

    partial void StopTray()
    {
        _tray?.Dispose();
        _tray = null;
    }

    partial void NotifyTrayMetadataChanged() => _tray?.RefreshMetadata();

    private (TrayMenuStrings Strings, bool OverlayVisible, bool OverlayAvailable) GetTrayMenuState()
    {
        LocalizationSnapshot lang = _localization.Current;
        var strings = new TrayMenuStrings(
            Tooltip: lang.T("ui.app.title"),
            ShowUi: lang.T("tray.show_ui"),
            ToggleOsd: lang.T("tray.osd"),
            Exit: lang.T("tray.exit"));
        return (strings, Volatile.Read(ref _overlayVisible), Volatile.Read(ref _overlayAvailable));
    }

    private void ToggleOverlayFromTray()
    {
        if (!Volatile.Read(ref _overlayAvailable))
            return;
        bool next = !Volatile.Read(ref _overlayVisible);
        Volatile.Write(ref _overlayVisible, next);
        PersistOverlayVisibility(next);
    }

    private void ShowOrActivateUiAsync()
    {
        ThreadPool.QueueUserWorkItem(static state =>
        {
            if (TrySendUiControlCommand("activate"))
                return;

            string? uiPath = state!.ResolveUiExecutablePath();
            if (uiPath is null)
                return;

            try
            {
                var start = new ProcessStartInfo(uiPath)
                {
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(uiPath) ?? AppContext.BaseDirectory
                };
                using Process? child = Process.Start(start);
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
            {
                Console.Error.WriteLine(error.Message);
            }
        }, this, preferLocal: false);
    }

    private void ShutdownAllFromTray()
    {
        if (Interlocked.Exchange(ref _shutdownRequested, 1) != 0)
            return;

        ThreadPool.QueueUserWorkItem(static state =>
        {
            _ = TrySendUiControlCommand("quit");
            CloseRemainingUiProcesses(TimeSpan.FromSeconds(2.5));
            state!._stopping.Cancel();
        }, this, preferLocal: false);
    }

    private static bool TrySendUiControlCommand(string command)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", IpcEndpoint.UiControlPipeName,
                PipeDirection.Out, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            pipe.Connect(500);
            byte[] payload = Encoding.UTF8.GetBytes(command + "\n");
            pipe.Write(payload, 0, payload.Length);
            pipe.Flush();
            return true;
        }
        catch (Exception error) when (error is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void CloseRemainingUiProcesses(TimeSpan timeout)
    {
        Process[] procs = Process.GetProcessesByName("OpenPerf.UI");
        if (procs.Length == 0)
            return;

        long deadline = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        foreach (Process p in procs)
        {
            try
            {
                if (!p.HasExited && p.MainWindowHandle != 0)
                    _ = p.CloseMainWindow();
            }
            catch { }
        }

        foreach (Process p in procs)
        {
            try
            {
                int remainingMs = (int)Math.Max(0, (deadline - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency);
                if (!p.HasExited && remainingMs > 0)
                    p.WaitForExit(remainingMs);
            }
            catch { }
            finally
            {
                p.Dispose();
            }
        }
    }
}
#endif
