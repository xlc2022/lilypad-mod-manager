using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace NexusMods.App.UI.Pages.TextEdit;

/// <summary>
/// The text of a file, with what is needed to write it back the way it was stored.
/// </summary>
/// <param name="Text">The decoded text.</param>
/// <param name="Encoding">The encoding of the file.</param>
/// <param name="HasByteOrderMark">Whether the file starts with a byte order mark.</param>
internal record TextFileContents(string Text, Encoding Encoding, bool HasByteOrderMark)
{
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);

    // UTF-32 comes before UTF-16: its little-endian mark starts with the one of UTF-16
    private static readonly Encoding[] EncodingsWithByteOrderMark =
    [
        Utf8,
        new UTF32Encoding(bigEndian: false, byteOrderMark: true, throwOnInvalidCharacters: true),
        new UTF32Encoding(bigEndian: true, byteOrderMark: true, throwOnInvalidCharacters: true),
        new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true),
        new UnicodeEncoding(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true),
    ];

    /// <summary>
    /// Decodes the file. Returns false if it isn't Unicode text: saving such a file would damage it.
    /// </summary>
    public static bool TryDecode(byte[] bytes, [NotNullWhen(true)] out TextFileContents? contents)
    {
        contents = null;

        var markedEncoding = EncodingsWithByteOrderMark.FirstOrDefault(encoding => bytes.AsSpan().StartsWith(encoding.Preamble));
        var encoding = markedEncoding ?? Utf8;
        var offset = markedEncoding?.Preamble.Length ?? 0;

        try
        {
            var text = encoding.GetString(bytes, offset, bytes.Length - offset);
            if (text.Contains('\0')) return false;

            contents = new TextFileContents(text, encoding, HasByteOrderMark: markedEncoding is not null);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    /// <summary>
    /// Encodes new text the way the file was stored.
    /// </summary>
    public byte[] Encode(string text)
    {
        var bytes = Encoding.GetBytes(text);
        return HasByteOrderMark ? [..Encoding.Preamble, ..bytes] : bytes;
    }
}
