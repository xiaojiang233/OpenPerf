using System.Text.Json;
using OpenPerf.Core.Ipc;
using OpenPerf.Core.Reporting;

namespace OpenPerf.UI.Services;

/// <summary>Loads standalone game performance reports from Daemon IPC or local read-only JSON files.</summary>
public sealed class ReportLoaderService
{
    public static string ReportsDirectory => Path.Combine(IpcEndpoint.StateDirectory, "reports");

    public static string DefaultReportPath(Guid reportId) =>
        Path.Combine(ReportsDirectory, $"{reportId:D}.report.json");

    public async Task<GamePerformanceReport> ReadReportFileAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await JsonSerializer.DeserializeAsync(stream, OpenPerfJsonContext.Default.GamePerformanceReport, cancellationToken)
            .ConfigureAwait(false) ?? throw new JsonException("Report file is empty or invalid.");
    }

    public async Task<GamePerformanceReport?> TryReadLocalReportByIdAsync(Guid reportId, CancellationToken cancellationToken = default)
    {
        string path = DefaultReportPath(reportId);
        if (!File.Exists(path))
            return null;

        try
        {
            return await ReadReportFileAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public IReadOnlyList<ReportListItem> DiscoverLocalReports(int maxCount = 50)
    {
        var store = new ReportStore(ReportsDirectory);
        var results = new List<ReportListItem>();
        int offset = 0;
        while (results.Count < maxCount)
        {
            ReportListItem[] page = store.List(offset);
            if (page.Length == 0)
                break;
            results.AddRange(page);
            if (page.Length < 50)
                break;
            offset += page.Length;
        }
        return results;
    }
}
