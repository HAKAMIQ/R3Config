using System.IO;

namespace R3Config.Tests;

internal sealed class TestContext
{
    public string? TempRoot { get; private set; }

    // A run that takes screenshots for publication needs a root a reader can
    // see in the picture: the default one carries the owner's user name
    // through %TEMP%, which must not be published. R3_TEST_TEMP_ROOT replaces
    // it for that run only; unset, nothing about any other run changes.
    public string CreateTempRoot(string prefix)
    {
        var chosen = Environment.GetEnvironmentVariable("R3_TEST_TEMP_ROOT");
        var path = string.IsNullOrWhiteSpace(chosen)
            ? Path.Combine(
                Path.GetTempPath(),
                prefix,
                Guid.NewGuid().ToString("N"))
            : chosen;
        TempRoot = path;
        Directory.CreateDirectory(path);
        return path;
    }

    public void Cleanup()
    {
        var tempRoot = TempRoot;
        if (tempRoot is not null &&
            Directory.Exists(tempRoot))
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }
}
