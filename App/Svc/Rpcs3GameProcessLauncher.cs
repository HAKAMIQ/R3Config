using System.Diagnostics;
using R3Config.Application;

namespace R3Config.Svc;

public sealed class Rpcs3GameProcessLauncher : IRpcs3GameProcessLauncher
{
    public int Start(
        string executablePath,
        string workingDirectory,
        string bootTarget,
        bool noGui,
        string? configPath = null)
    {
        var process = Process.Start(StartInfo(
            executablePath,
            workingDirectory,
            bootTarget,
            noGui,
            configPath));
        if (process is null)
        {
            throw new InvalidOperationException(
                "RPCS3 did not create a process.");
        }

        using (process)
        {
            return process.Id;
        }
    }

    internal static ProcessStartInfo StartInfo(
        string executablePath,
        string workingDirectory,
        string bootTarget,
        bool noGui,
        string? configPath = null)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false
        };
        if (noGui)
        {
            startInfo.ArgumentList.Add(Rpcs3CommandLine.NoGui);
        }

        if (configPath is not null)
        {
            startInfo.ArgumentList.Add(Rpcs3CommandLine.Config);
            startInfo.ArgumentList.Add(configPath);
        }

        startInfo.ArgumentList.Add(bootTarget);
        return startInfo;
    }
}
