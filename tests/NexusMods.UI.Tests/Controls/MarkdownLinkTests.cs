using System.Reactive.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using NexusMods.App.UI.Controls.MarkdownRenderer;
using NexusMods.Sdk;
using NSubstitute;

namespace NexusMods.UI.Tests.Controls;

public class MarkdownLinkTests(IServiceProvider provider) : AUiTest(provider)
{
    [Theory]
    [InlineData("https://example.com/guide", true)]
    [InlineData("http://example.com/", true)]
    [InlineData("file://server/share/tool.exe", false)]
    [InlineData("steam://run/1091500", false)]
    [InlineData("ms-settings:display", false)]
    public async Task OnlyWebPagesAreOpened(string link, bool isOpened)
    {
        var osInterop = Substitute.For<IOSInterop>();
        using var client = new HttpClient();
        var viewModel = new MarkdownRendererViewModel(Provider, NullLogger<MarkdownRendererViewModel>.Instance, osInterop, client);
        await viewModel.OpenLinkCommand.Execute(link);
        osInterop.Received(isOpened ? 1 : 0).OpenUri(Arg.Any<Uri>());
    }
}
