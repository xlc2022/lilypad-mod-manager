using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using NexusMods.Paths;
using NexusMods.Sdk.Settings;

namespace NexusMods.SingleProcess;

/// <summary>
/// A shared file that is used to synchronize the main process and client processes. It holds the id and start time of
/// the main process, and the port it listens on.
/// </summary>
public sealed class SyncFile : IDisposable
{
    // The process id in the upper half, the port in the lower half
    private const int ProcessAndPort = 0;
    // Process ids are reused, so the start time tells whether it is still the same process
    private const int StartTime = 1;

    private readonly MultiProcessSharedArray _sharedArray;
    private readonly AbsolutePath _lockFile;
    private readonly ILogger<SyncFile> _logger;

    /// <summary>
    /// DI constructor
    /// </summary>
    public SyncFile(ILogger<SyncFile> logger, ISettingsManager settingsManager)
    {
        var settings = settingsManager.Get<CliSettings>();
        _logger = logger;
        _logger.LogDebug("Using Sync File: {SyncFile}", settings.SyncFile);
        _sharedArray = new MultiProcessSharedArray(settings.SyncFile, itemCount: 8);
        _lockFile = settings.SyncFile.AppendExtension(new Extension(".lock"));
    }
    
    /// <summary>
    /// True if the main process is running and accepts commands
    /// </summary>
    public bool IsMainRunning => GetSyncInfo() is { Process: not null, Port: not 0 };
    
    /// <summary>
    /// Returns the current process and port that's stored in the sync file. The port is 0 while the process is still
    /// starting.
    /// </summary>
    /// <returns></returns>
    public (Process? Process, int Port) GetSyncInfo()
    {
        var rawValue = _sharedArray.Get(ProcessAndPort);
        var startTime = _sharedArray.Get(StartTime);
        var processId = (int)(rawValue >> 32);
        var port = (int) rawValue;
        
        
        _logger.LogDebug("Sync file contents: {Port}, {ProcessId}", port, processId);

        if (processId == 0) return (null, port);
        return (GetProcess(processId, startTime), port);
    }

    /// <summary>
    /// Flags this process as the main process, returns false if another process is already the main process.
    /// </summary>
    /// <param name="port">The port this process listens on, or 0 if it doesn't accept commands yet.</param>
    public bool TrySetMain(int port)
    {
        using var _ = SharedFile.Open(_lockFile, FileShare.None);

        var (process, _) = GetSyncInfo();
        if (process is not null && process.Id != Environment.ProcessId)
            return false;

        using var current = Process.GetCurrentProcess();
        // The start time goes first: readers don't take the lock, and must not see this process id with another start time
        Write(StartTime, GetStartTime(current)!.Value);
        Write(ProcessAndPort, ((ulong)Environment.ProcessId << 32) | (uint)port);
        return true;
    }

    /// <summary>
    /// Removes this process from the file, if it is the main process.
    /// </summary>
    public void ClearMain()
    {
        using var _ = SharedFile.Open(_lockFile, FileShare.None);
        if ((int)(_sharedArray.Get(ProcessAndPort) >> 32) == Environment.ProcessId)
            Write(ProcessAndPort, 0);
    }

    /// <inheritdoc/>
    public void Dispose() => _sharedArray.Dispose();

    private void Write(int index, ulong value)
    {
        while (!_sharedArray.CompareAndSwap(index, _sharedArray.Get(index), value)) { }
    }

    /// <summary>
    /// Returns the process with the given id and start time, or null if it isn't running any more
    /// </summary>
    private static Process? GetProcess(int pid, ulong startTime)
    {
        try
        {
            var process = Process.GetProcessById(pid);
            return GetStartTime(process) == startTime ? process : null;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception or IOException)
        {
            // It doesn't exist, has just ended, or belongs to the system or another user, so it isn't this app
            return null;
        }
    }

    /// <summary>
    /// A value that is the same for every process that asks for it, or null if the process has ended.
    /// </summary>
    private static ulong? GetStartTime(Process process)
    {
        if (!OperatingSystem.IsLinux()) return (ulong)process.StartTime.ToUniversalTime().Ticks;

        // On Linux, Process.StartTime is calculated from the current time and differs between processes.
        // The fields after the program name are: state (3rd), ..., start time (22nd).
        var stat = File.ReadAllText($"/proc/{process.Id}/stat");
        var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
        return fields[0] is "Z" or "X" ? null : ulong.Parse(fields[19]);
    }
}
