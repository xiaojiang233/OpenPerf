using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using OpenPerf.Core.Ipc;
using OpenPerf.Core.Localization;
using OpenPerf.Core.Models;
using OpenPerf.Daemon;

#if OPENPERF_WINDOWS
if (args is ["--help"] or ["-h"] or ["--cli", ..] && !Console.IsOutputRedirected)
    OpenPerf.Platform.Windows.WindowsTrayIcon.AttachParentConsole();
#endif
try { Console.OutputEncoding = new UTF8Encoding(false); }
catch (IOException) { }
var localization = new LocalizationService();
if (args is ["--help"] or ["-h"])
{
    Console.WriteLine(localization.T("cli.usage"));
    return 0;
}
if (args is ["--cli", ..])
    return await RunCliAsync(args, localization);
if (args is not ([] or ["--config", _]))
{
    Console.Error.WriteLine(localization.T("cli.usage"));
    return 2;
}

using var stop = new CancellationTokenSource();
using var sigterm = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM,
    context => { context.Cancel = true; stop.Cancel(); });
Console.CancelKeyPress += CancelDaemon;
try
{
    string stateDirectory = IpcEndpoint.StateDirectory;
    string configPath = args.Length == 2 ? args[1] : Path.Combine(stateDirectory, "config.json");
    MonitorConfig config = args.Length == 2 || File.Exists(configPath)
        ? JsonSerializer.Deserialize(File.ReadAllBytes(configPath), OpenPerfJsonContext.Default.MonitorConfig)
            ?? throw new JsonException("Configuration must be a JSON object.")
        : new MonitorConfig();
    config.Validate();
    config = config with { ProcessFilter = config.ProcessFilter?.UpgradeLegacyDefaults() };
    localization.SetLocale(config.Locale);

    if (OperatingSystem.IsWindows())
    {
        Directory.CreateDirectory(stateDirectory);
    }
    else
    {
        const UnixFileMode UserOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(stateDirectory, UserOnly);
        File.SetUnixFileMode(stateDirectory, UserOnly);
    }

    using var instanceLock = new FileStream(Path.Combine(stateDirectory, "daemon.lock"),
        FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    var monitor = new MonitorHost(config, localization, stop, configPath);
    using (monitor)
    {
        monitor.Start();
        Task server = new IpcServer(monitor).RunAsync(stop.Token);
        if (!server.IsCompleted)
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, localization.T("cli.daemon_listening"),
                OperatingSystem.IsWindows() ? @"\\.\pipe\openperf.v1" : IpcEndpoint.UnixSocketPath));
        await server;
    }

    if (monitor.Failure is { } failure)
        throw failure;
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(localization.T("cli.startup_error"));
    Console.Error.WriteLine(error.Message);
    return 1;
}
finally
{
    Console.CancelKeyPress -= CancelDaemon;
}

void CancelDaemon(object? sender, ConsoleCancelEventArgs eventArgs)
{
    eventArgs.Cancel = true;
    stop.Cancel();
}

static async Task<int> RunCliAsync(string[] arguments, ILocalizationService language)
{
    IpcRequest? request = arguments switch
    {
        ["--cli", IpcCommands.Status or IpcCommands.Sensors or IpcCommands.Start or IpcCommands.Stop or
            IpcCommands.GetConfig or IpcCommands.GetProcessFilter or IpcCommands.ListReports]
            => new(arguments[1]),
        ["--cli", IpcCommands.GetReport or IpcCommands.DeleteReport, string report] when Guid.TryParse(report, out Guid id)
            => new(arguments[1], ReportId: id),
        ["--cli", IpcCommands.TestProcessFilter, string process] when uint.TryParse(process, out uint pid)
            => new(IpcCommands.TestProcessFilter, ProcessId: pid),
        ["--cli", "latest_report"] => new(IpcCommands.ListReports),
        ["--cli", IpcCommands.SetLocale, string locale] => new(IpcCommands.SetLocale, Locale: locale),
        ["--cli", IpcCommands.SetOverlay, "on"] => new(IpcCommands.SetOverlay, Visible: true),
        ["--cli", IpcCommands.SetOverlay, "off"] => new(IpcCommands.SetOverlay, Visible: false),
        _ => null
    };

    if (request is null)
    {
        Console.Error.WriteLine(language.T("cli.usage"));
        return 2;
    }

    try
    {
        IpcResponse reply = await IpcEndpoint.SendAsync(request);
        if (arguments[1] == "latest_report" && reply.Ok)
            reply = reply.Reports is { Length: > 0 } reports
                ? await IpcEndpoint.SendAsync(new IpcRequest(IpcCommands.GetReport, ReportId: reports[0].ReportId))
                : IpcResponse.Failure("report_not_found", language.T("error.report_not_found"));
        var consoleJson = new OpenPerfJsonContext(new JsonSerializerOptions(OpenPerfJsonContext.Default.Options)
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        Console.WriteLine(JsonSerializer.Serialize(reply, consoleJson.IpcResponse));
        return reply.Ok ? 0 : 1;
    }
    catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or JsonException)
    {
        Console.Error.WriteLine(language.T("cli.connection_error"));
        Console.Error.WriteLine(error.Message);
        return 1;
    }
}
