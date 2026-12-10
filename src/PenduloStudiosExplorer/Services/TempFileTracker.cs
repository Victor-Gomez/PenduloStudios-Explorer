using System.Diagnostics;
using System.IO;

namespace PenduloStudiosExplorer.Services;

/// <summary>
/// Owns a per-process scratch directory (<c>PenduloStudiosExplorer/pid_&lt;pid&gt;/</c> under the OS temp
/// folder) that extracted sound/video/PNG frames are written into. Scoped by PID so concurrent
/// instances never clobber each other; dead-process folders are swept on startup, and callers can
/// eagerly <see cref="Release"/> superseded media files instead of waiting for process exit.
/// </summary>
public sealed class TempFileTracker
{
    private static string RootDirectory => Path.Combine(Path.GetTempPath(), "PenduloStudiosExplorer");

    public string ScratchDirectory { get; } = Path.Combine(RootDirectory, $"pid_{Environment.ProcessId}");

    public TempFileTracker()
    {
        SweepDeadSessions();
        Directory.CreateDirectory(ScratchDirectory);
    }

    /// <summary>Returns a fresh, unique file path inside the scratch dir with the given extension (leading dot).</summary>
    public string CreateTempFile(string extension)
    {
        Directory.CreateDirectory(ScratchDirectory);
        return Path.Combine(ScratchDirectory, $"{Guid.NewGuid():N}{extension}");
    }

    /// <summary>Creates and returns a fresh, unique subdirectory inside the scratch dir.</summary>
    public string CreateTempDirectory()
    {
        string path = Path.Combine(ScratchDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>
    /// Best-effort deletion of a superseded temp file inside <see cref="ScratchDirectory"/> so
    /// browsing many large Bink videos or audio tracks does not accumulate gigabytes until exit.
    /// </summary>
    public void Release(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return;
        try
        {
            string full = Path.GetFullPath(path);
            if (!full.StartsWith(ScratchDirectory, StringComparison.OrdinalIgnoreCase))
                return;
            if (File.Exists(full))
                File.Delete(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // LibVLC may still be releasing its handle; Cleanup() on exit will sweep it.
        }
    }

    /// <summary>Deletes this session's scratch directory and everything in it. Best-effort; individual failures are swallowed.</summary>
    public void Cleanup()
    {
        try
        {
            if (Directory.Exists(ScratchDirectory))
                Directory.Delete(ScratchDirectory, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void SweepDeadSessions()
    {
        try
        {
            if (!Directory.Exists(RootDirectory))
                return;

            foreach (string entry in Directory.EnumerateFileSystemEntries(RootDirectory))
            {
                string name = Path.GetFileName(entry);
                if (name.StartsWith("pid_", StringComparison.Ordinal) && int.TryParse(name.AsSpan(4), out int pid))
                {
                    if (pid == Environment.ProcessId || IsProcessAlive(pid))
                        continue;
                }

                try
                {
                    if (Directory.Exists(entry))
                        Directory.Delete(entry, recursive: true);
                    else if (File.Exists(entry))
                        File.Delete(entry);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using Process p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
