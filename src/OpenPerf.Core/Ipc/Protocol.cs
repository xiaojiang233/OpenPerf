using System.Text.Json.Serialization;
using OpenPerf.Core.Abstractions;
using OpenPerf.Core.Models;
using OpenPerf.Core.ProcessFilter;
using OpenPerf.Core.Reporting;

namespace OpenPerf.Core.Ipc;

public static class IpcCommands
{
    public const int Version = 1;
    public const string Status = "status";
    public const string Sensors = "sensors";
    public const string ListReports = "list_reports";
    public const string GetReport = "get_report";
    public const string DeleteReport = "delete_report";
    public const string WaitForReport = "wait_for_report";
    public const string GetProcessFilter = "get_process_filter";
    public const string SetProcessFilter = "set_process_filter";
    public const string TestProcessFilter = "test_process_filter";
    public const string Start = "start";
    public const string Stop = "stop";
    public const string GetConfig = "getConfig";
    public const string SetConfig = "setConfig";
    public const string SetOverlay = "setOverlay";
    public const string SetLocale = "setLocale";
    public const string GetHardwareSpecs = "get_hardware_specs";
    public const string ReloadPawnIo = "reload_pawnio";
    public const string Shutdown = "shutdown";
}

public sealed record IpcRequest(string Command, bool? Visible = null, string? Locale = null,
    MonitorConfig? Config = null, int ProtocolVersion = IpcCommands.Version, SensorSubscriptionMask? SensorMask = null,
    Guid? ReportId = null, int ReportOffset = 0, long? AfterEventSequence = null, bool? UiActive = null,
    ProcessFilterConfig? ProcessFilter = null, uint? ProcessId = null, bool? EnablePawnIo = null);
public sealed record IpcError(string Code, string Message);
public sealed record RecordingStarted(Guid SessionId, DateTimeOffset StartedUtc);
public sealed record DaemonStatus(
    LiveMetrics Live, GpuVendor GpuVendor, bool OverlayVisible, bool OverlayAvailable,
    Guid? ActiveSessionId, bool IsFinalizing, long TimestampFrequency,
    SessionSummary? LastSession, IpcError? RecordingError, string Locale, HardwareStatus? Hardware = null,
    PawnIoStatus PawnIoStatus = PawnIoStatus.UnsupportedPlatform);

public sealed record IpcResponse(
    bool Ok, IpcError? Error = null, DaemonStatus? Status = null, MonitorConfig? Config = null,
    RecordingStarted? Recording = null, SessionSummary? Summary = null, bool? Visible = null,
    string? Locale = null, string? Message = null,
    int ProtocolVersion = IpcCommands.Version, GamePerformanceReport? Report = null, ReportListItem[]? Reports = null,
    string? Event = null, ReportNotice? ReportReady = null, ProcessFilterConfig? ProcessFilter = null,
    ProcessFilterDecision? ProcessDecision = null, SystemHardwareSpecs? HardwareSpecs = null)
{
    public static IpcResponse Failure(string code, string message) => new(false, new(code, message));
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    IncludeFields = true,
    NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(IpcRequest))]
[JsonSerializable(typeof(IpcResponse))]
[JsonSerializable(typeof(MonitorConfig))]
[JsonSerializable(typeof(SessionSummary))]
[JsonSerializable(typeof(GamePerformanceReport))]
[JsonSerializable(typeof(ProcessFilterConfig))]
[JsonSerializable(typeof(SystemHardwareSpecs))]
public sealed partial class OpenPerfJsonContext : JsonSerializerContext;
