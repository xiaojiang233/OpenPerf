using System.Text.Json;
using OpenPerf.Core.Ipc;

namespace OpenPerf.Core.Reporting;

public sealed class ReportStore(string directory)
{
    private string PathFor(Guid id) => Path.Combine(directory, $"{id:D}.report.json");

    public string Save(GamePerformanceReport report)
    {
        Directory.CreateDirectory(directory);
        string path = PathFor(report.ReportId);
        string temporary = path + ".tmp";
        using (FileStream output = File.Create(temporary))
            JsonSerializer.Serialize(output, report, OpenPerfJsonContext.Default.GamePerformanceReport);
        File.Move(temporary, path);
        return path;
    }

    public GamePerformanceReport? Get(Guid id)
    {
        string path = PathFor(id);
        if (!File.Exists(path))
            return null;
        using FileStream input = File.OpenRead(path);
        return JsonSerializer.Deserialize(input, OpenPerfJsonContext.Default.GamePerformanceReport);
    }

    public ReportListItem[] List(int offset = 0)
    {
        if (!Directory.Exists(directory))
            return [];

        var items = new List<ReportListItem>();
        foreach (string path in Directory.EnumerateFiles(directory, "*.report.json")
            .OrderByDescending(File.GetLastWriteTimeUtc))
        {
            string filename = Path.GetFileName(path);
            if (!Guid.TryParse(filename.AsSpan(0, filename.Length - ".report.json".Length), out Guid id))
                continue;
            if (offset > 0)
            {
                offset--;
                continue;
            }
            GamePerformanceReport? report;
            try { report = Get(id); }
            catch (Exception error) when (error is IOException or JsonException) { continue; }
            if (report is not null)
                items.Add(new ReportListItem(id, report.GameDisplayName, report.EndedUtc, path,
                    report.DurationSeconds, report.Frames.AverageFps));
            if (items.Count == 50)
                break;
        }
        return items.ToArray();
    }

    public bool Delete(Guid id)
    {
        string path = PathFor(id);
        if (!File.Exists(path))
            return false;
        File.Delete(path);
        return true;
    }
}
