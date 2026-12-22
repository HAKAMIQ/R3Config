namespace R3Config.Svc;

// What an installed rpcs3.exe accepts on its command line, read from the file
// itself: the build that last wrote the log can be another one. It starts
// nothing.
public static class Rpcs3CommandLine
{
    public const string NoGui = "--no-gui";

    // Boots with the built-in defaults and this file only (System.cpp, cfg_mode::config_override).
    public const string Config = "--config";

    private const int WindowBytes = 1024 * 1024;

    // The option name as the program stores it (rpcs3/rpcs3.cpp, arg_no_gui;
    // rpcs3/main.cpp in older builds). Messages that only mention the option
    // go on after it and do not count.
    private static ReadOnlySpan<byte> NoGuiName => "\0no-gui\0"u8;

    // False when the file cannot be read: a start with the normal window always
    // works, and an unknown option would stop RPCS3 with an error.
    public static bool SupportsNoGui(string exePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exePath);
        try
        {
            using var file = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var window = new byte[WindowBytes];
            var kept = 0;
            while (file.ReadAtLeast(window.AsSpan(kept), window.Length - kept, throwOnEndOfStream: false) is var read and > 0)
            {
                var filled = window.AsSpan(0, kept + read);
                if (filled.IndexOf(NoGuiName) >= 0)
                {
                    return true;
                }

                // The name can lie across two windows.
                kept = Math.Min(filled.Length, NoGuiName.Length - 1);
                filled[^kept..].CopyTo(window);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return false;
    }
}
