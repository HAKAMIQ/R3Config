using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace R3Config.Svc;

internal enum ProcessImageMatch
{
    Match,
    Mismatch,

    // Windows did not let this user read the path. It proves neither identity
    // nor absence, so no caller may treat it as either.
    Unreadable
}

// The executable path of a running process. MainModule needs the right to read
// the process memory, which an elevated RPCS3 or one that is still loading
// refuses; QueryFullProcessImageNameW needs only the limited query right.
// https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-queryfullprocessimagenamew
internal static class ProcessImagePath
{
    private const uint QueryLimitedInformation = 0x1000;
    private const int MaxPathChars = 32_767;

    public static ProcessImageMatch Compare(
        Process process,
        string expectedPath,
        Func<Process, string?>? read = null)
    {
        var actualPath = (read ?? TryRead)(process);
        if (string.IsNullOrWhiteSpace(actualPath))
        {
            return ProcessImageMatch.Unreadable;
        }

        try
        {
            return SamePath(actualPath, expectedPath)
                ? ProcessImageMatch.Match
                : ProcessImageMatch.Mismatch;
        }
        catch (Exception ex) when (
            ex is ArgumentException or
            InvalidDataException or
            IOException or
            NotSupportedException or
            UnauthorizedAccessException)
        {
            // The path was read and its text differs from the expected one.
            return ProcessImageMatch.Mismatch;
        }
    }

    public static string? TryRead(Process process)
    {
        try
        {
            if (process.MainModule?.FileName is { Length: > 0 } path)
            {
                return path;
            }
        }
        catch (Exception ex) when (
            ex is InvalidOperationException or
            Win32Exception or
            NotSupportedException)
        {
            // The limited query below may still be allowed.
        }

        return QueryImageName(process);
    }

    internal static string? QueryImageName(Process process)
    {
        int processId;
        try
        {
            processId = process.Id;
        }
        catch (InvalidOperationException)
        {
            return null;
        }

        using var handle = OpenProcess(QueryLimitedInformation, false, (uint)processId);
        if (handle.IsInvalid)
        {
            return null;
        }

        var buffer = new char[MaxPathChars];
        var length = (uint)buffer.Length;
        return QueryFullProcessImageName(handle, 0, buffer, ref length) && length > 0
            ? new string(buffer, 0, (int)length)
            : null;
    }

    // MainModule keeps a junction in the path and the limited query resolves
    // it, so the final targets are compared when the texts differ.
    private static bool SamePath(string actualPath, string expectedPath)
    {
        var actual = Path.GetFullPath(actualPath);
        var expected = Path.GetFullPath(expectedPath);
        if (actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return File.Exists(actual) &&
               File.Exists(expected) &&
               CanPath.GetPath(actual).Equals(
                   CanPath.GetPath(expected),
                   StringComparison.OrdinalIgnoreCase);
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern SafeProcessHandle OpenProcess(
        uint desiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
        uint processId);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(
        SafeProcessHandle process,
        uint flags,
        [Out] char[] imageName,
        ref uint length);
}
