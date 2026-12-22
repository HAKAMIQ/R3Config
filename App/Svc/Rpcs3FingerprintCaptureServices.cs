using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using R3Config.Application;

namespace R3Config.Svc;

public sealed class Rpcs3OwnedProcessController
    : IRpcs3OwnedProcessController
{
    private const int MinimumClientWidth = 320;
    private const int MinimumClientHeight = 180;

    private static readonly TimeSpan StartTimeTolerance =
        TimeSpan.FromMilliseconds(500);

    private readonly Func<Process, string?> _readImagePath;

    public Rpcs3OwnedProcessController()
        : this(ProcessImagePath.TryRead)
    {
    }

    internal Rpcs3OwnedProcessController(
        Func<Process, string?> readImagePath)
    {
        _readImagePath = readImagePath ??
            throw new ArgumentNullException(nameof(readImagePath));
    }

    private enum OpenState
    {
        Opened,

        // Ended, or another executable or start time: not the launched process.
        NotOurs,

        // Still there, but its identity could not be read.
        Unreadable
    }

    public bool TryAttach(
        string executablePath,
        int processId,
        out DateTime processStartedUtc)
    {
        processStartedUtc = default;
        if (TryOpenLaunched(
                executablePath,
                processId,
                out var process) != OpenState.Opened)
        {
            return false;
        }

        using (process)
        {
            try
            {
                processStartedUtc =
                    process.StartTime.ToUniversalTime();
                return true;
            }
            catch (Exception ex) when (
                ex is InvalidOperationException or
                Win32Exception or
                NotSupportedException)
            {
                return false;
            }
        }
    }

    public bool IsRunning(
        string executablePath,
        int processId,
        DateTime processStartedUtc)
    {
        var state = TryOpenOwned(
            executablePath,
            processId,
            processStartedUtc,
            out var process);
        if (state != OpenState.Opened)
        {
            // An attached process that cannot be read now has not ended:
            // reporting an exit would leave it running without an owner.
            return state == OpenState.Unreadable;
        }

        using (process)
        {
            try
            {
                return !process.HasExited;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }
    }

    public bool IsGameStartupReady(
        string executablePath,
        int processId,
        DateTime processStartedUtc)
    {
        if (TryOpenOwned(
                executablePath,
                processId,
                processStartedUtc,
                out var process) != OpenState.Opened)
        {
            return false;
        }

        using (process)
        {
            try
            {
                process.Refresh();
                if (process.HasExited || !process.Responding)
                {
                    return false;
                }

                var window = process.MainWindowHandle;
                if (window == IntPtr.Zero ||
                    !IsWindowVisible(window) ||
                    IsIconic(window))
                {
                    return false;
                }

                _ = GetWindowThreadProcessId(
                    window,
                    out var windowProcessId);
                if (windowProcessId != (uint)processId)
                {
                    return false;
                }

                if (!GetClientRect(window, out var clientRect))
                {
                    return false;
                }

                return clientRect.Width >= MinimumClientWidth &&
                       clientRect.Height >= MinimumClientHeight;
            }
            catch (Exception ex) when (
                ex is InvalidOperationException or
                Win32Exception or
                NotSupportedException)
            {
                return false;
            }
        }
    }

    public async Task<Rpcs3OwnedProcessStopResult> StopAsync(
        string executablePath,
        int processId,
        DateTime launchedUtc,
        TimeSpan gracefulTimeout,
        CancellationToken cancellationToken)
    {
        var state = TryOpenOwned(
            executablePath,
            processId,
            launchedUtc,
            out var process);
        if (state == OpenState.Unreadable)
        {
            return new Rpcs3OwnedProcessStopResult(
                Stopped: false,
                Error: "The identity of the running process could not be read, so it was not stopped.");
        }

        if (state != OpenState.Opened)
        {
            return new Rpcs3OwnedProcessStopResult(
                Stopped: true);
        }

        using (process)
        {
            try
            {
                if (process.HasExited)
                {
                    return new Rpcs3OwnedProcessStopResult(
                        Stopped: true);
                }

                var closeRequested = process.CloseMainWindow();
                if (closeRequested &&
                    await WaitForExitAsync(
                        process,
                        gracefulTimeout,
                        cancellationToken))
                {
                    return new Rpcs3OwnedProcessStopResult(
                        Stopped: true);
                }

                process.Refresh();
                if (process.HasExited)
                {
                    return new Rpcs3OwnedProcessStopResult(
                        Stopped: true);
                }

                process.Kill(entireProcessTree: true);
                var forcedExit = await WaitForExitAsync(
                    process,
                    TimeSpan.FromSeconds(5),
                    cancellationToken);

                return forcedExit
                    ? new Rpcs3OwnedProcessStopResult(
                        Stopped: true,
                        Forced: true)
                    : new Rpcs3OwnedProcessStopResult(
                        Stopped: false,
                        Forced: true,
                        Error: "RPCS3 did not exit after the owned process tree was terminated.");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (
                ex is ArgumentException or
                InvalidOperationException or
                Win32Exception or
                NotSupportedException)
            {
                return new Rpcs3OwnedProcessStopResult(
                    Stopped: false,
                    Error: ex.Message);
            }
        }
    }

    private static async Task<bool> WaitForExitAsync(
        Process process,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (process.HasExited)
        {
            return true;
        }

        using var timeoutSource =
            CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken);
        timeoutSource.CancelAfter(timeout);

        try
        {
            await process.WaitForExitAsync(timeoutSource.Token);
            return true;
        }
        catch (OperationCanceledException)
            when (!cancellationToken.IsCancellationRequested)
        {
            return process.HasExited;
        }
    }

    private OpenState TryOpenOwned(
        string executablePath,
        int processId,
        DateTime processStartedUtc,
        out Process process)
    {
        process = null!;
        var state = TryOpenLaunched(
            executablePath,
            processId,
            out var candidate);
        if (state != OpenState.Opened)
        {
            return state;
        }

        try
        {
            var actualStartedUtc =
                candidate.StartTime.ToUniversalTime();
            if ((actualStartedUtc - processStartedUtc).Duration() >
                StartTimeTolerance)
            {
                candidate.Dispose();
                return OpenState.NotOurs;
            }

            process = candidate;
            return OpenState.Opened;
        }
        catch (Exception ex) when (
            ex is InvalidOperationException or
            Win32Exception or
            NotSupportedException)
        {
            candidate.Dispose();
            return ex is InvalidOperationException
                ? OpenState.NotOurs
                : OpenState.Unreadable;
        }
    }

    private OpenState TryOpenLaunched(
        string executablePath,
        int processId,
        out Process process)
    {
        process = null!;
        if (processId <= 0 || string.IsNullOrWhiteSpace(executablePath))
        {
            return OpenState.NotOurs;
        }

        Process? candidate = null;
        try
        {
            candidate = Process.GetProcessById(processId);
            var match = candidate.HasExited
                ? ProcessImageMatch.Mismatch
                : ProcessImagePath.Compare(
                    candidate,
                    executablePath,
                    _readImagePath);

            // A process that ended while it was being read has no path either.
            if (match == ProcessImageMatch.Unreadable && candidate.HasExited)
            {
                match = ProcessImageMatch.Mismatch;
            }

            if (match != ProcessImageMatch.Match)
            {
                candidate.Dispose();
                return match == ProcessImageMatch.Unreadable
                    ? OpenState.Unreadable
                    : OpenState.NotOurs;
            }

            process = candidate;
            return OpenState.Opened;
        }
        catch (Exception ex) when (
            ex is ArgumentException or
            InvalidOperationException)
        {
            // No process has this id, or it ended.
            candidate?.Dispose();
            return OpenState.NotOurs;
        }
        catch (Exception ex) when (
            ex is Win32Exception or
            NotSupportedException)
        {
            candidate?.Dispose();
            return OpenState.Unreadable;
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(
        IntPtr hWnd,
        out uint processId);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(
        IntPtr hWnd,
        out Rect rect);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public readonly int Width => Math.Max(0, Right - Left);

        public readonly int Height => Math.Max(0, Bottom - Top);
    }
}
