using System.ComponentModel;
using System.Diagnostics;
using CliWrap;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Paths;
using NexusMods.Sdk;

namespace NexusMods.Backend.OS;

internal partial class WindowsInterop : IOSInterop
{
    private readonly IOSInformation _os;
    private readonly ILogger _logger;
    private readonly IFileSystem _fileSystem;
    private readonly IProcessRunner _processRunner;

    public WindowsInterop(IServiceProvider serviceProvider)
    {
        _os = serviceProvider.GetRequiredService<IOSInformation>();
        Debug.Assert(_os.IsWindows, "this interop only supports Windows");

        _logger = serviceProvider.GetRequiredService<ILogger<WindowsInterop>>();
        _fileSystem = serviceProvider.GetRequiredService<IFileSystem>();
        _processRunner = serviceProvider.GetRequiredService<IProcessRunner>();
    }

    public AbsolutePath GetRunningExecutablePath(out string rawPath)
    {
        rawPath = Environment.ProcessPath ?? throw new NotSupportedException("Unable to get process path");
        return _fileSystem.FromUnsanitizedFullPath(rawPath);
    }

    /// <summary>
    /// Opens a file or link with the application Windows has for it. No shell gets to see <paramref name="target"/>, so
    /// nothing in it can be taken for a command.
    /// </summary>
    private static ProcessStartInfo CreateOpenRequest(string target) => new(target) { UseShellExecute = true };

    private void Open(string target)
    {
        try
        {
            // There is no process if an application that is already running opens it
            using var process = System.Diagnostics.Process.Start(CreateOpenRequest(target));
        }
        catch (Win32Exception e)
        {
            _logger.LogError(e, "Windows couldn't open `{Target}`", target);
        }
    }

    public void OpenUri(Uri uri)
    {
        Debug.Assert(!uri.IsFile, $"use {nameof(OpenFile)} for opening file `{uri}`");
        Open(uri.AbsoluteUri);
    }

    public void OpenFile(AbsolutePath filePath)
    {
        if (!Helper.AssertIsFile(filePath, _logger)) return;
        Open(filePath.ToNativeSeparators(_fileSystem.OS));
    }

    public void OpenDirectory(AbsolutePath directoryPath)
    {
        if (!Helper.AssertIsDirectory(directoryPath, _logger)) return;

        // NOTE(erri120): Calling `explorer.exe` directly will return a stub process that
        // exists immediately. The process lifetime isn't tied to the window.
        // https://ss64.com/nt/explorer.html
        var nativePath = directoryPath.ToNativeSeparators(_fileSystem.OS);
        var command = Cli.Wrap("explorer.exe").WithArguments($@"""{nativePath}""")
            .WithValidation(CommandResultValidation.None);
        _processRunner.Run(command, logOutput: false);
    }

    public void OpenFileInDirectory(AbsolutePath filePath)
    {
        // NOTE(erri120): Calling `explorer.exe` directly will return a stub process that
        // exists immediately. The process lifetime isn't tied to the window.
        // https://ss64.com/nt/explorer.html
        var nativePath = filePath.ToNativeSeparators(_fileSystem.OS);
        var command = Cli.Wrap("explorer.exe").WithArguments($@"/select,""{nativePath}""")
            .WithValidation(CommandResultValidation.None);
        _processRunner.Run(command, logOutput: false);
    }

    private FileSystemMount[] GetFileSystemMountsImpl()
    {
        var mounts = DriveInfo
            .GetDrives()
            .Where(drive => drive.DriveType == DriveType.Fixed)
            .Select(drive => new FileSystemMount(
                Source: drive.Name,
                Target: _fileSystem.FromUnsanitizedFullPath(drive.RootDirectory.FullName),
                Type: drive.DriveFormat,
                BytesTotal: Size.FromLong(drive.TotalSize),
                BytesAvailable: Size.FromLong(drive.AvailableFreeSpace)
            ))
            .ToArray();

        return mounts;
    }

    public ValueTask<FileSystemMount[]> GetFileSystemMounts(CancellationToken cancellationToken = default)
    {
        var mounts = GetFileSystemMountsImpl();
        return new ValueTask<FileSystemMount[]>(mounts);
    }

    public ValueTask<FileSystemMount?> GetFileSystemMount(AbsolutePath path, CancellationToken cancellationToken = default)
    {
        var mounts = GetFileSystemMountsImpl();
        var target = mounts.FirstOrDefault(mount => path.InFolder(mount.Target));
        return new ValueTask<FileSystemMount?>(target);
    }
}
