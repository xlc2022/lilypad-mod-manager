using System.Text;
using FluentAssertions;
using NexusMods.App.UI.Pages.TextEdit;

namespace NexusMods.UI.Tests.Pages;

public class TextFileContentsTests
{
    public static TheoryData<string, byte[]> Preambles => new()
    {
        { "utf-8", [] },
        { "utf-8", [0xEF, 0xBB, 0xBF] },
        { "utf-16", [0xFF, 0xFE] },
        { "utf-16BE", [0xFE, 0xFF] },
        { "utf-32", [0xFF, 0xFE, 0x00, 0x00] },
    };

    [Theory]
    [MemberData(nameof(Preambles))]
    public void TextIsWrittenBackTheWayItWasStored(string encodingName, byte[] preamble)
    {
        const string text = "name = \"Küçük 夜\"\r\nvalue = 1\n";
        byte[] stored = [..preamble, ..Encoding.GetEncoding(encodingName).GetBytes(text)];

        TextFileContents.TryDecode(stored, out var contents).Should().BeTrue();

        contents!.Text.Should().Be(text);
        contents.Encode(contents.Text).Should().Equal(stored);
    }

    [Fact]
    public void FilesThatAreNotUnicodeTextAreRefused()
    {
        // "é" in Windows-1252
        TextFileContents.TryDecode([0x63, 0x61, 0x66, 0xE9], out _).Should().BeFalse();
        // Binary data
        TextFileContents.TryDecode([0x4D, 0x5A, 0x00, 0x01], out _).Should().BeFalse();
    }
}
