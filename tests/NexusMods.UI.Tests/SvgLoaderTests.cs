using System.Text;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Svg.Skia;
using FluentAssertions;
using NexusMods.Sdk.Resources;
using NexusMods.UI.Sdk.Resources;

namespace NexusMods.UI.Tests;

public class SvgLoaderTests(IServiceProvider provider) : AUiTest(provider)
{
    private const string Svg = """<svg xmlns="http://www.w3.org/2000/svg" width="20" height="10"><rect width="20" height="10" fill="red"/></svg>""";

    [Theory]
    [InlineData(Svg)]
    [InlineData("\uFEFF" + Svg)]
    [InlineData("\n  " + Svg)]
    [InlineData("""<?xml version="1.0" encoding="UTF-8"?><!DOCTYPE svg PUBLIC "-//W3C//DTD SVG 1.1//EN" "http://www.w3.org/Graphics/SVG/1.1/DTD/svg11.dtd">""" + Svg)]
    // Illustrator defines the namespaces as entities
    [InlineData("""<!DOCTYPE svg PUBLIC "-//W3C//DTD SVG 1.1//EN" "http://www.w3.org/Graphics/SVG/1.1/DTD/svg11.dtd" [<!ENTITY ns_svg "http://www.w3.org/2000/svg">]><svg xmlns="&ns_svg;" width="20" height="10"><rect width="20" height="10" fill="red"/></svg>""")]
    public async Task SvgImagesAreRecognized(string svg)
    {
        await OnUi(async () =>
        {
            var image = await Load(Encoding.UTF8.GetBytes(svg));
            image.Should().BeOfType<SvgImage>().Which.Size.Should().Be(new Avalonia.Size(20, 10));
        });
    }

    [Theory]
    [InlineData("<html><body/></html>")]
    [InlineData("not an image")]
    [InlineData("")]
    public async Task OtherDataGoesToTheNextLoader(string data)
    {
        var act = () => Load(Encoding.UTF8.GetBytes(data));
        await act.Should().ThrowAsync<NotAnSvgException>();
    }

    private static async Task<IImage> Load(byte[] data)
    {
        var loader = ResourceLoader
            .Create<string, byte[]>((_, _) => ValueTask.FromResult(new Resource<byte[]> { Data = data }))
            .EnableSvgSupport<string, Bitmap>(_ => ResourceLoader.Create<string, Bitmap>((_, _) => throw new NotAnSvgException()));

        return (await loader.LoadResourceAsync("image", CancellationToken.None)).Data;
    }

    private class NotAnSvgException : Exception;
}
