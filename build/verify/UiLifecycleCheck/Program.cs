using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Headless;
using Avalonia.Threading;
using OpenPerf.Core.Engine;
using OpenPerf.Core.Models;
using OpenPerf.Core.Reporting;
using OpenPerf.UI;
using OpenPerf.UI.Services;
using OpenPerf.UI.ViewModels;
using OpenPerf.UI.Views;
using ScottPlot.Avalonia;
using ScottPlot.Plottables;

AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions
{
    UseHeadlessDrawing = false,
    ShouldRenderOnUIThread = true
}).SetupWithoutStarting();

DirectoryInfo fixtures = Directory.CreateTempSubdirectory("openperf-ui-lifecycle-");
try
{
    string first = CreateReport(fixtures, 8);
    string second = CreateReport(fixtures, 14);
    var localization = new LocalizationManager("en-US");
    var config = new ConfigPersistenceService();
    using var daemon = new DaemonClientService(localization, config, startBackgroundLoops: false);
    using var pawnIo = new PawnIoCoordinator(localization, daemon);
    using var hardware = new HardwareOverviewViewModel(localization, daemon, pawnIo);
    using var monitoring = new GameMonitoringViewModel(localization, config, daemon);
    using var settings = new SettingsViewModel(localization, config, daemon, pawnIo);
    var reportLoader = new ReportLoaderService();
    var sessionLoader = new SessionLoaderService();
    using var reports = new ReportsViewModel(localization, daemon, reportLoader, sessionLoader, isStandaloneMode: true);
    var pages = new ContentPresenter();
    pages.DataTemplates.Add(new FuncDataTemplate<HardwareOverviewViewModel>((_, _) => new HardwareOverviewView()));
    pages.DataTemplates.Add(new FuncDataTemplate<GameMonitoringViewModel>((_, _) => new GameMonitoringView()));
    pages.DataTemplates.Add(new FuncDataTemplate<SettingsViewModel>((_, _) => new SettingsView()));
    pages.DataTemplates.Add(new FuncDataTemplate<ReportsViewModel>((_, _) => new ReportsView()));
    var host = new Window { Width = 1140, Height = 800, Content = pages };
    host.Show();

    Task superseded = reports.LoadReportFileAsync(first);
    Task latest = reports.LoadReportFileAsync(second);
    WaitFor(Task.WhenAll(superseded, latest));
    Check(reports.CurrentReport?.GameDisplayName == "Fixture 14", "A superseded load replaced the selected report.");

    using Process process = Process.GetCurrentProcess();
    for (int i = 0; i < 8; i++)
        RunCycle(i, pages, reports, hardware, monitoring, settings, first, second, localization, daemon, reportLoader, sessionLoader);
    var start = Sample(process);
    var retired = new List<WeakReference>();
    const int cycles = 96;
    for (int i = 0; i < cycles; i++)
    {
        retired.AddRange(RunCycle(i, pages, reports, hardware, monitoring, settings, first, second,
            localization, daemon, reportLoader, sessionLoader));
        if (i + 1 == cycles / 2)
        {
            var midpoint = Sample(process);
            Console.WriteLine($"After {i + 1} cycles: handles {midpoint.Handles}, managed bytes {midpoint.Managed}, GC committed bytes {midpoint.Committed}, private bytes {midpoint.Private}.");
        }
    }
    var end = Sample(process);
    host.Close();

    var retained = retired.Select((reference, index) => (Reference: reference, Index: index))
        .Where(item => item.Reference.IsAlive).ToArray();
    Console.WriteLine($"{cycles} report switches, {cycles * 4} page mounts, {cycles * 6} chart tab renders, {cycles} report windows and {cycles} popups.");
    Console.WriteLine($"Retired views/windows alive: {retained.Length}/{retired.Count}.");
    foreach (var (reference, index) in retained)
        Console.WriteLine($"  Cycle {index / 6 + 1}, retired {reference.Target?.GetType().Name ?? "collected"}.");
    Console.WriteLine($"After warm-up -> after stress: handles {start.Handles} -> {end.Handles}, managed bytes {start.Managed} -> {end.Managed}, GC committed bytes {start.Committed} -> {end.Committed}, private bytes {start.Private} -> {end.Private}.");
    Check(retained.Length == 0, "A detached page or closed window is still reachable.");
    Check(end.Handles <= start.Handles + 8, "Handle count grew after the stress run.");
    Check(end.Managed <= start.Managed + 2 * 1024 * 1024, "Live managed heap grew after the stress run.");
}
finally
{
    fixtures.Delete(recursive: true);
}

[MethodImpl(MethodImplOptions.NoInlining)]
static WeakReference[] RunCycle(int index, ContentPresenter pages, ReportsViewModel reports, HardwareOverviewViewModel hardware,
    GameMonitoringViewModel monitoring, SettingsViewModel settings, string first, string second,
    LocalizationManager localization, DaemonClientService daemon, ReportLoaderService reportLoader, SessionLoaderService sessionLoader)
{
    var hardwareView = Mount<HardwareOverviewView>(pages, hardware);
    var monitoringView = Mount<GameMonitoringView>(pages, monitoring);
    var settingsView = Mount<SettingsView>(pages, settings);
    var reportsView = Mount<ReportsView>(pages, reports);

    string path = index % 2 == 0 ? first : second;
    WaitFor(reports.LoadReportFileAsync(path));
    Check(reports.LoadedTimeline is { HasFrameData: true } data && data.FrameTimesSeconds.Length <= 4000,
        "The report timeline did not load or exceeded its chart budget.");
    var plot = reportsView.FindControl<AvaPlot>("ReportPlot")!;
    foreach (ReportChartTab tab in Enum.GetValues<ReportChartTab>())
    {
        reports.SelectedChartTab = tab;
        Dispatcher.UIThread.RunJobs();
        Check(plot.Plot.GetPlottables().OfType<Scatter>().Any(), $"No series on {tab}.");
    }
    AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
    pages.Content = null;
    Check(!plot.Plot.GetPlottables().Any(), "A detached report view retained plot series.");

    var reportWindow = new ReportWindow { DataContext = reports };
    reportWindow.Show();
    Dispatcher.UIThread.RunJobs();
    reportWindow.Close();
    using var popupVm = new PostGamePopupViewModel(localization, daemon, reportLoader, sessionLoader, _ => { }, () => { });
    var popup = new PostGamePopupWindow { DataContext = popupVm };
    popup.Show();
    WaitFor(popupVm.LoadReportAsync(Guid.Empty, path));
    Check(popupVm.Timeline is { HasFrameData: true }, "The popup timeline did not load.");
    popup.Close();
    Check(!popup.FindControl<AvaPlot>("MiniFpsPlot")!.Plot.GetPlottables().Any(), "A closed popup retained plot series.");
    Dispatcher.UIThread.RunJobs();
    return [new(hardwareView), new(monitoringView), new(settingsView), new(reportsView), new(reportWindow), new(popup)];
}

static (int Handles, long Managed, long Committed, long Private) Sample(Process process)
{
    AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
    Dispatcher.UIThread.RunJobs();
    GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    GC.WaitForPendingFinalizers();
    Dispatcher.UIThread.RunJobs();
    GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    process.Refresh();
    return (process.HandleCount, GC.GetTotalMemory(false), GC.GetGCMemoryInfo().TotalCommittedBytes, process.PrivateMemorySize64);
}

static T Mount<T>(ContentPresenter presenter, ViewModelBase viewModel) where T : Control
{
    presenter.Content = viewModel;
    Dispatcher.UIThread.RunJobs();
    return presenter.Child as T ?? throw new InvalidOperationException($"Could not mount {typeof(T).Name}.");
}

static void WaitFor(Task task)
{
    long start = Stopwatch.GetTimestamp();
    while (!task.IsCompleted)
    {
        Dispatcher.UIThread.RunJobs();
        Check(Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(15), "Timed out waiting for a report load.");
        Thread.Sleep(1);
    }
    task.GetAwaiter().GetResult();
}

static string CreateReport(DirectoryInfo fixtures, int frameTime)
{
    DirectoryInfo folder = fixtures.CreateSubdirectory(frameTime.ToString(CultureInfo.InvariantCulture));
    string framesPath = Path.Combine(folder.FullName, "frames.csv");
    using (var frames = File.CreateText(framesPath))
    {
        frames.WriteLine("timestamp_us,process_id,frame_time_ms,source");
        for (int i = 0; i < 12_000; i++)
            frames.WriteLine(FormattableString.Invariant($"{i * 1000},1,{frameTime + i % 5},1"));
    }
    string sensorsPath = Path.Combine(folder.FullName, "sensor_samples.csv");
    using (var sensors = File.CreateText(sensorsPath))
    {
        sensors.WriteLine("timestamp_ns,sensor_id,value");
        string[] series = ["cpu.load_percent", "cpu.temperature_c", "cpu.effective_mhz", "cpu.package_watts"];
        for (int i = 0; i < 100; i++)
            foreach (string id in series)
                sensors.WriteLine(FormattableString.Invariant($"{i * 100_000_000L},{id},{20 + i % 60}"));
    }
    var summary = new SessionSummary(Guid.NewGuid(), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 12,
        FrameAnalyzer.Analyze([frameTime]), SessionEnergy.Empty, 0, 0, framesPath, null, null,
        Path.Combine(folder.FullName, "summary.json"), SensorSamplesCsvPath: sensorsPath);
    var game = new GameIdentity(new(1, 1), $"Fixture {frameTime}", "Fixture.exe", null, null);
    return new ReportStore(folder.FullName).Save(new GameReportEngine().Build(summary, [frameTime], game, GameHardware.Unknown, false));
}

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
