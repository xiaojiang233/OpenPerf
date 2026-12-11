#if OPENPERF_WINDOWS
using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenPerf.Core.Abstractions;
using OpenPerf.Core.Localization;
using OpenPerf.Core.Models;
using OpenPerf.Platform.Windows;

namespace OpenPerf.Daemon;

internal sealed partial class MonitorHost
{
    private Thread? _overlayThread;

    partial void StartOverlay()
    {
        MonitorConfig settings = Volatile.Read(ref _config);
        _overlayThread = StartWorker("OpenPerf overlay", () => RunOverlay(settings));
    }

    partial void JoinOverlay() => _overlayThread?.Join();

    partial void SyncPreferredFrameTarget(IFrameCollector collector)
    {
        if (collector is PresentMonFrameCollector pm)
        {
            uint recording = Volatile.Read(ref _autoCapturePid);
            pm.SetPreferredProcessId(recording != 0 ? recording : Volatile.Read(ref _trackedGamePid));
        }
    }

    private void RunOverlay(MonitorConfig settings)
    {
        try
        {
            LocalizationSnapshot language = _localization.Current;
            using var renderer = new Direct2DOverlayRenderer(language, settings.EnableHotkeys);
            OsdSensorMask activeMask = settings.OsdSensors;
            OverlayCorner activeCorner = settings.OverlayCorner;
            OverlayFontSize activeFontSize = settings.OverlayFontSize;
            bool activePixelShift = settings.EnableOsdPixelShift;
            renderer.SetSensorMask(activeMask);
            renderer.SetStyle(activeCorner, activeFontSize);
            renderer.SetPixelShiftEnabled(activePixelShift);
            var gameDetector = new WindowsGameDetector();
            Func<uint, bool> allowsOverlay = AllowsOverlay;
            Volatile.Write(ref _overlayVisible, settings.EnableOverlay);
            Volatile.Write(ref _overlayAvailable, renderer.IsAvailable);
            long nextRender = 0;
            bool wasShown = false;
            WaitHandle stop = _stopping.Token.WaitHandle;
            while (!_stopping.IsCancellationRequested)
            {
                OverlayCommands commands = renderer.PumpEvents();
                if ((commands & OverlayCommands.ToggleOverlay) != 0)
                {
                    bool nextVisible = !Volatile.Read(ref _overlayVisible);
                    Volatile.Write(ref _overlayVisible, nextVisible);
                    PersistOverlayVisibility(nextVisible);
                }
                if ((commands & OverlayCommands.ToggleRecording) != 0)
                    _commands.Enqueue(new RecordingCommand(RecordingAction.Toggle));

                LocalizationSnapshot nowLanguage = _localization.Current;
                if (language.Locale != nowLanguage.Locale)
                {
                    renderer.SetLanguage(nowLanguage);
                    language = nowLanguage;
                    nextRender = 0;
                }

                MonitorConfig current = Volatile.Read(ref _config);
                if (current.OsdSensors != activeMask)
                {
                    activeMask = current.OsdSensors;
                    renderer.SetSensorMask(activeMask);
                    nextRender = 0;
                }
                if (current.OverlayCorner != activeCorner || current.OverlayFontSize != activeFontSize)
                {
                    activeCorner = current.OverlayCorner;
                    activeFontSize = current.OverlayFontSize;
                    renderer.SetStyle(activeCorner, activeFontSize);
                    nextRender = 0;
                }
                if (current.EnableOsdPixelShift != activePixelShift)
                {
                    activePixelShift = current.EnableOsdPixelShift;
                    renderer.SetPixelShiftEnabled(activePixelShift);
                }
                long now = Stopwatch.GetTimestamp();
                bool wantOverlay = Volatile.Read(ref _overlayVisible);
                bool hasTarget = false;
                GameWindowTarget target = default;
                if (wantOverlay)
                    hasTarget = gameDetector.TryResolveTargetWindow(current.TargetProcessId, current.OverlayGameWindowsOnly, out target, allowsOverlay);

                Volatile.Write(ref _trackedGamePid, hasTarget && current.OverlayGameWindowsOnly ? target.ProcessId : 0);

                bool shouldShow = wantOverlay && hasTarget;
                if (shouldShow != wasShown)
                {
                    renderer.SetVisible(shouldShow);
                    wasShown = shouldShow;
                    if (shouldShow)
                    {
                        renderer.SyncPlacement(in target, now);
                        OverlaySnapshot latest = _live.Read();
                        ReadOnlySpan<float> plot = latest.Plot;
                        renderer.Render(latest.Metrics, plot[..latest.PlotCount]);
                        renderer.SyncPlacement(in target, now);
                        nextRender = now + Stopwatch.Frequency * current.OverlayRefreshIntervalMs / 1000L;
                    }
                }
                else if (shouldShow)
                {
                    renderer.SyncPlacement(in target, now);
                    if (now >= nextRender)
                    {
                        OverlaySnapshot latest = _live.Read();
                        ReadOnlySpan<float> plot = latest.Plot;
                        renderer.Render(latest.Metrics, plot[..latest.PlotCount]);
                        renderer.SyncPlacement(in target, now);
                        nextRender = now + Stopwatch.Frequency * current.OverlayRefreshIntervalMs / 1000L;
                    }
                }

                if (stop.WaitOne(16))
                    break;
            }
        }
        catch (Exception error) when (error is ExternalException or DllNotFoundException)
        {
            Console.Error.WriteLine(_localization.T("error.overlay_unavailable"));
            Console.Error.WriteLine(error.Message);
        }
        finally
        {
            Volatile.Write(ref _trackedGamePid, 0);
            Volatile.Write(ref _overlayAvailable, false);
            Volatile.Write(ref _overlayVisible, false);
        }
    }
}
#endif
