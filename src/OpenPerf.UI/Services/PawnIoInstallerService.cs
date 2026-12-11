using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using OpenPerf.Core.Models;

namespace OpenPerf.UI.Services;

public enum PawnIoInstallStage
{
    Idle,
    Downloading,
    Installing,
    Reloading,
    Succeeded,
    Failed
}

public readonly record struct PawnIoInstallProgress(PawnIoInstallStage Stage, int Percent, string? Message = null);

/// <summary>Handles offline or official GitHub Release download, elevated UAC setup, and live Daemon hot-reload for PawnIO.</summary>
public sealed class PawnIoInstallerService
{
    private const string ReleaseApiUrl = "https://api.github.com/repos/namazso/PawnIO.Setup/releases/latest";
    private const string FallbackDownloadUrl = "https://github.com/namazso/PawnIO.Setup/releases/latest/download/PawnIO_setup.exe";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("OpenPerf", "1.0"));
        return client;
    }

    public async Task<(bool Ok, PawnIoStatus FinalStatus, string? ErrorMessage)> InstallAndActivateAsync(
        DaemonClientService daemon,
        IProgress<PawnIoInstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
            return (false, PawnIoStatus.UnsupportedPlatform, "Unsupported platform.");

        string? downloadedTemp = null;
        try
        {
            string? installerPath = FindLocalOfflineInstaller();
            if (installerPath is null)
            {
                progress?.Report(new(PawnIoInstallStage.Downloading, 0));
                downloadedTemp = Path.Combine(Path.GetTempPath(), $"OpenPerf-PawnIO_setup-{Guid.NewGuid():N}.exe");
                await DownloadInstallerAsync(downloadedTemp, progress, cancellationToken).ConfigureAwait(false);
                installerPath = downloadedTemp;
            }

            if (!LooksLikeValidPe(installerPath))
                return (false, PawnIoStatus.NotInstalled, "Invalid installer executable.");

            progress?.Report(new(PawnIoInstallStage.Installing, 100));
            var startInfo = new ProcessStartInfo(installerPath)
            {
                UseShellExecute = true,
                Verb = "runas"
            };

            using Process? setupProcess = Process.Start(startInfo);
            if (setupProcess is null)
                return (false, PawnIoStatus.NotInstalled, "Failed to launch installer.");

            await setupProcess.WaitForExitAsync(cancellationToken).ConfigureAwait(false);

            progress?.Report(new(PawnIoInstallStage.Reloading, 100));
            IpcCommandResult reloadResult = await daemon.ReloadPawnIoAsync(enable: true, cancellationToken).ConfigureAwait(false);
            PawnIoStatus status = reloadResult.Response?.Status?.PawnIoStatus ?? daemon.PawnIoStatus;
            if (status == PawnIoStatus.Active)
            {
                progress?.Report(new(PawnIoInstallStage.Succeeded, 100));
                return (true, status, null);
            }

            return (false, status, null);
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            progress?.Report(new(PawnIoInstallStage.Failed, 0, ex.Message));
            return (false, daemon.PawnIoStatus, ex.Message);
        }
        finally
        {
            if (downloadedTemp is not null)
            {
                try { File.Delete(downloadedTemp); }
                catch { }
            }
        }
    }

    private static string? FindLocalOfflineInstaller()
    {
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "drivers", "PawnIO_setup.exe"),
            Path.Combine(AppContext.BaseDirectory, "PawnIO_setup.exe")
        ];
        foreach (string path in candidates)
        {
            if (File.Exists(path) && LooksLikeValidPe(path))
                return path;
        }
        return null;
    }

    private static async Task DownloadInstallerAsync(
        string destinationPath,
        IProgress<PawnIoInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        string downloadUrl = await ResolveDownloadUrlAsync(cancellationToken).ConfigureAwait(false);
        using HttpResponseMessage response = await Http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        long totalBytes = response.Content.Headers.ContentLength ?? -1;
        await using Stream input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using FileStream output = File.Create(destinationPath);

        byte[] buffer = new byte[64 * 1024];
        long readTotal = 0;
        int lastPercent = -1;
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            readTotal += read;
            if (totalBytes > 0)
            {
                int pct = Math.Clamp((int)(readTotal * 100 / totalBytes), 0, 100);
                if (pct != lastPercent)
                {
                    lastPercent = pct;
                    progress?.Report(new(PawnIoInstallStage.Downloading, pct));
                }
            }
        }
    }

    private static async Task<string> ResolveDownloadUrlAsync(CancellationToken cancellationToken)
    {
        try
        {
            using HttpResponseMessage apiResp = await Http.GetAsync(ReleaseApiUrl, cancellationToken).ConfigureAwait(false);
            if (!apiResp.IsSuccessStatusCode)
                return FallbackDownloadUrl;

            await using Stream jsonStream = await apiResp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using JsonDocument doc = await JsonDocument.ParseAsync(jsonStream, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (doc.RootElement.TryGetProperty("assets", out JsonElement assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement asset in assets.EnumerateArray())
                {
                    string? name = asset.TryGetProperty("name", out JsonElement n) ? n.GetString() : null;
                    string? url = asset.TryGetProperty("browser_download_url", out JsonElement u) ? u.GetString() : null;
                    if (name is not null &&
                        name.Equals("PawnIO_setup.exe", StringComparison.OrdinalIgnoreCase) &&
                        url is not null &&
                        url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    {
                        return url;
                    }
                }
            }
        }
        catch { }

        return FallbackDownloadUrl;
    }

    private static bool LooksLikeValidPe(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < 100 * 1024)
                return false;
            Span<byte> magic = stackalloc byte[2];
            using FileStream fs = File.OpenRead(path);
            return fs.Read(magic) == 2 && magic[0] == 0x4D && magic[1] == 0x5A; // MZ
        }
        catch
        {
            return false;
        }
    }
}
