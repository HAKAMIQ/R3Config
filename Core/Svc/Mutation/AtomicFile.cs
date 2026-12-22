using System.Diagnostics;

namespace R3Config.Svc;

public enum AtomicCommit
{
    // The new file takes the name; nothing of the old file is kept.
    Move,

    // File.Replace: the new file takes the content and the old file's
    // attributes and access rules stay. A missing target is created.
    Replace
}

// The one way a whole file is written: an exclusive temporary file beside the
// target, flushed to the disk, then one rename. A crash or a failed write
// leaves the old file or the new one, never a part, and a hardlinked target
// name never writes through to the linked file. PatchFileTransactionService
// stages several files before its first commit and keeps its own writer.
public static class AtomicFile
{
    // beforeCommit gets the temporary file's path when its content is on the
    // disk; when it throws, the target is untouched.
    public static void Write(string path, ReadOnlySpan<byte> content, AtomicCommit commit, Action<string>? beforeCommit = null, string? backup = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (backup is not null && commit != AtomicCommit.Replace)
        {
            throw new ArgumentException("Only a replace keeps a backup.", nameof(backup));
        }

        var target = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(target) ?? throw new ArgumentException("The target has no parent directory.", nameof(path));
        var temp = Path.Combine(directory, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");
        // Set once the file is ours: a failed create deletes nothing.
        var created = false;
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 16 * 1024, FileOptions.WriteThrough))
            {
                created = true;
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            beforeCommit?.Invoke(temp);
            if (commit == AtomicCommit.Move)
            {
                File.Move(temp, target, overwrite: true);
            }
            else if (File.Exists(target))
            {
                File.Replace(temp, target, backup, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(temp, target);
            }

            created = false;
        }
        finally
        {
            if (created)
            {
                Remove(temp);
            }
        }
    }

    // A failed cleanup must not hide why the write failed.
    private static void Remove(string temp)
    {
        try
        {
            File.Delete(temp);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"R3Config temporary file cleanup failed: {ex.Message}");
        }
    }
}
