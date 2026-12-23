using System.Text;
using System.Text.RegularExpressions;
using System.Text.Unicode;

namespace NexusMods.Games.FOMOD;

/// <summary>
/// Reads the text of a FOMOD script.
/// </summary>
internal static partial class FomodScriptText
{
    public static string Decode(byte[] bytes)
    {
        // A byte order mark wins over the encoding that is passed in
        using var reader = new StreamReader(new MemoryStream(bytes), GetEncodingWithoutMark(bytes), detectEncodingFromByteOrderMarks: true);

        // The text is decoded, and the XML parser would complain about an encoding that it can't apply to a string
        return DeclaredEncodingRegex().Replace(reader.ReadToEnd(), "${start}");
    }

    private static Encoding GetEncodingWithoutMark(byte[] bytes)
    {
        switch (bytes)
        {
            case [(byte)'<', 0, ..]: return Encoding.Unicode;
            case [0, (byte)'<', ..]: return Encoding.BigEndianUnicode;
        }

        // Many scripts name the wrong encoding and are really UTF-8. Text in another encoding with special characters is
        // practically never valid UTF-8.
        if (Utf8.IsValid(bytes)) return Encoding.UTF8;

        var match = DeclaredEncodingRegex().Match(Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 256)));
        if (!match.Success) return Encoding.UTF8;

        // Code pages such as windows-1252 aren't part of the default encodings of .NET
        var name = match.Groups["name"].Value;
        return CodePagesEncodingProvider.Instance.GetEncoding(name) ?? Encoding.GetEncoding(name);
    }

    [GeneratedRegex("""^(?<start>\s*<\?xml[^>]*?)\sencoding\s*=\s*["'](?<name>[^"']+)["']""")]
    private static partial Regex DeclaredEncodingRegex();
}
