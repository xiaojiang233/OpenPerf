using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;

namespace OpenPerf.Core.Windows;

public static class WindowsLogonTask
{
    private const string TaskName = @"\OpenPerf";
    private static readonly XNamespace TaskNamespace = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    public static bool IsEnabled()
    {
        if (!OperatingSystem.IsWindows())
            return false;
        try
        {
            if (!Run(out string xml, "/Query", "/TN", TaskName, "/XML"))
                return false;
            XElement task = XDocument.Parse(xml).Root!;
            return (bool?)task.Element(TaskNamespace + "Settings")?.Element(TaskNamespace + "Enabled") != false;
        }
        catch
        {
            return false;
        }
    }

    public static bool SetEnabled(bool enabled, string? executable)
    {
        if (!OperatingSystem.IsWindows())
            return false;
        try
        {
            return enabled
                ? executable is not null && Register(executable)
                : Run(out _, "/Delete", "/TN", TaskName, "/F") ||
                    (Run(out string tasks, "/Query", "/FO", "CSV", "/NH") &&
                        !tasks.Split('\n').Any(line => line.StartsWith($"\"{TaskName}\",", StringComparison.OrdinalIgnoreCase)));
        }
        catch
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool Register(string target)
    {
        WindowsProtectedPaths.RequireFile(target);
        string workDir = Path.GetDirectoryName(target)!;
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        if (identity.User?.Value is not { } userSid)
            return false;

        string escapedUser = SecurityElement.Escape(userSid)!;
        string escapedCmd = SecurityElement.Escape(target)!;
        string escapedDir = SecurityElement.Escape(workDir)!;
        string protectedDirectory = WindowsProtectedPaths.CreateWorkDirectory(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        string tempXml = Path.Combine(protectedDirectory, "Task.xml");
        try
        {
            string xml = $"""
                <?xml version="1.0" encoding="UTF-16"?>
                <Task version="1.3" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
                  <RegistrationInfo>
                    <Description>OpenPerf background hardware &amp; game telemetry monitor</Description>
                  </RegistrationInfo>
                  <Triggers>
                    <LogonTrigger>
                      <Enabled>true</Enabled>
                      <UserId>{escapedUser}</UserId>
                    </LogonTrigger>
                  </Triggers>
                  <Principals>
                    <Principal id="Author">
                      <UserId>{escapedUser}</UserId>
                      <LogonType>InteractiveToken</LogonType>
                      <RunLevel>HighestAvailable</RunLevel>
                    </Principal>
                  </Principals>
                  <Settings>
                    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                    <AllowHardTerminate>false</AllowHardTerminate>
                    <StartWhenAvailable>true</StartWhenAvailable>
                    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                    <Priority>7</Priority>
                  </Settings>
                  <Actions Context="Author">
                    <Exec>
                      <Command>{escapedCmd}</Command>
                      <WorkingDirectory>{escapedDir}</WorkingDirectory>
                    </Exec>
                  </Actions>
                </Task>
                """;
            File.WriteAllText(tempXml, xml, Encoding.Unicode);
            return Run(out _, "/Create", "/TN", TaskName, "/XML", tempXml, "/F");
        }
        finally
        {
            File.Delete(tempXml);
            Directory.Delete(protectedDirectory);
        }
    }

    private static bool Run(out string output, params string[] arguments)
    {
        output = string.Empty;
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);

        using Process? process = Process.Start(start);
        if (process is null)
            return false;

        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(5000))
        {
            try { process.Kill(); }
            catch (InvalidOperationException) when (process.HasExited) { }
            _ = process.WaitForExit(2000);
            return false;
        }
        Task.WhenAll(stdout, stderr).GetAwaiter().GetResult();
        output = stdout.GetAwaiter().GetResult();
        return process.ExitCode == 0;
    }
}
