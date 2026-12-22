using System.Diagnostics;
using NexusMods.Paths;

namespace NexusMods.SingleProcess;

/// <summary>
/// Opens files that other copies of the app use too.
/// </summary>
internal static class SharedFile
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Opens or creates the file. Waits a few seconds while another process keeps it locked; every other failure is
    /// thrown right away.
    /// </summary>
    public static Stream Open(AbsolutePath path, FileShare share)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return path.Open(FileMode.OpenOrCreate, FileAccess.ReadWrite, share);
            }
            catch (IOException e) when (IsLocked(e) && sw.Elapsed < Timeout)
            {
                Thread.Sleep(millisecondsTimeout: 20);
            }
        }
    }

    private static bool IsLocked(IOException e)
    {
        // Windows: ERROR_SHARING_VIOLATION and ERROR_LOCK_VIOLATION, Linux: EWOULDBLOCK
        if (OperatingSystem.IsWindows()) return (e.HResult & 0xFFFF) is 32 or 33;
        return e.HResult == 11;
    }
}
