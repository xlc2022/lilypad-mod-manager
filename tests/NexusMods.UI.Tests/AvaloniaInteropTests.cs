using Avalonia.Platform.Storage;
using FluentAssertions;
using NexusMods.App.UI;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace NexusMods.UI.Tests;

public class AvaloniaInteropTests
{
    [Fact]
    public async Task AFailingFilePickerIsNotACancel()
    {
        var storageProvider = Substitute.For<IStorageProvider>();
        storageProvider.OpenFilePickerAsync(Arg.Any<FilePickerOpenOptions>()).ThrowsAsync(new IOException("portal is broken"));

        var interop = new AvaloniaInterop();
        interop.RegisterStorageProvider(storageProvider);

        var act = () => interop.OpenFilePickerAsync(new FilePickerOpenOptions());
        await act.Should().ThrowAsync<IOException>();
    }
}
