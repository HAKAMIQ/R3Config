using System.IO;
using System.Runtime.CompilerServices;

namespace R3Config.Tests;

// Windows builds the local and roaming application data folders from
// USERPROFILE and APPDATA. This runs before any test code, so R3Config code in
// this process, and every program it starts, writes to a folder of this run and
// never to the settings of the user. A killed run leaves only that folder.
internal static class TestUserFolder
{
    private static readonly string Root = Path.Combine(
        Path.GetTempPath(), "R3TestUser", $"{Environment.ProcessId}-{Guid.NewGuid():N}");

#pragma warning disable CA2255 // The folders have to move before the first test is reached.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Move()
    {
        var local = Path.Combine(Root, "AppData", "Local");
        var roaming = Path.Combine(Root, "AppData", "Roaming");
        Directory.CreateDirectory(local);
        Directory.CreateDirectory(roaming);
        Environment.SetEnvironmentVariable("USERPROFILE", Root);
        Environment.SetEnvironmentVariable("LOCALAPPDATA", local);
        Environment.SetEnvironmentVariable("APPDATA", roaming);

        if (!Same(Environment.SpecialFolder.LocalApplicationData, local) ||
            !Same(Environment.SpecialFolder.ApplicationData, roaming))
        {
            throw new InvalidOperationException(
                "The application data folders did not move to the test folder; no test may run against the real ones.");
        }

        AppDomain.CurrentDomain.ProcessExit += (_, _) => Remove();
    }

    private static bool Same(Environment.SpecialFolder folder, string expected) =>
        Environment.GetFolderPath(folder).Equals(expected, StringComparison.OrdinalIgnoreCase);

    private static void Remove()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The system cleans its temp folder; the result of the run stands.
        }
    }
}
