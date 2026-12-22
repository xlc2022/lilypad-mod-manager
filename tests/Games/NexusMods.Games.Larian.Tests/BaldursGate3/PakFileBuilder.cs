using System.Text;
using K4os.Compression.LZ4;

namespace NexusMods.Games.Larian.Tests.BaldursGate3;

/// <summary>
/// Writes small .pak files (version 18, nothing compressed but the file list).
/// </summary>
internal static class PakFileBuilder
{
    private const int HeaderSize = 4 + 4 + 8 + 4 + 1 + 1 + 16 + 2;

    public static string Meta(string name, string uuid, params (string Name, string Uuid)[] dependencies)
    {
        var dependencyNodes = string.Concat(dependencies.Select(dependency => $"""
            <node id="ModuleShortDesc"><attribute id="Name" type="LSString" value="{dependency.Name}"/><attribute id="UUID" type="FixedString" value="{dependency.Uuid}"/></node>
            """));
        return $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <save><region id="Config"><node id="root"><children>
              <node id="Dependencies"><children>{dependencyNodes}</children></node>
              <node id="ModuleInfo"><attribute id="Name" type="LSString" value="{name}"/><attribute id="UUID" type="FixedString" value="{uuid}"/></node>
            </children></node></region></save>
            """;
    }

    public static byte[] Create(params (string Path, string Contents)[] files)
    {
        var (header, contents, fileList) = CreateParts(fileListOffset: null, files);
        return [..header, ..contents, ..fileList];
    }

    /// <summary>
    /// A pak whose file list is at the given offset, without taking up the space before it.
    /// </summary>
    public static Stream CreateLarge(long fileListOffset, params (string Path, string Contents)[] files)
    {
        var (header, contents, fileList) = CreateParts(fileListOffset, files);
        return new StreamWithGap([..header, ..contents], fileListOffset, fileList);
    }

    private static (byte[] Header, byte[] Contents, byte[] FileList) CreateParts(long? fileListOffset, (string Path, string Contents)[] files)
    {
        using var contents = new MemoryStream();
        using var entries = new MemoryStream();
        using var entryWriter = new BinaryWriter(entries);
        foreach (var (path, text) in files)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            var name = new byte[256];
            Encoding.UTF8.GetBytes(path, name);
            entryWriter.Write(name);
            entryWriter.Write((uint)(HeaderSize + contents.Position));
            entryWriter.Write((ushort)0);
            entryWriter.Write((byte)0); // part
            entryWriter.Write((byte)0); // not compressed
            entryWriter.Write((uint)bytes.Length);
            entryWriter.Write((uint)bytes.Length);
            contents.Write(bytes);
        }

        var compressed = new byte[LZ4Codec.MaximumOutputSize((int)entries.Length)];
        var compressedSize = LZ4Codec.Encode(entries.ToArray(), compressed);
        using var fileList = new MemoryStream();
        using var fileListWriter = new BinaryWriter(fileList);
        fileListWriter.Write(files.Length);
        fileListWriter.Write(compressedSize);
        fileListWriter.Write(compressed, 0, compressedSize);

        using var header = new MemoryStream();
        using var headerWriter = new BinaryWriter(header);
        headerWriter.Write("LSPK"u8);
        headerWriter.Write(18u);
        headerWriter.Write((ulong)(fileListOffset ?? HeaderSize + contents.Length));
        headerWriter.Write((uint)fileList.Length);
        headerWriter.Write((byte)0);
        headerWriter.Write((byte)0);
        headerWriter.Write(new byte[16]);
        headerWriter.Write((ushort)1);
        return (header.ToArray(), contents.ToArray(), fileList.ToArray());
    }

    private sealed class StreamWithGap(byte[] start, long endOffset, byte[] end) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => endOffset + end.Length;
        public override long Position { get; set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = 0;
            for (; read < count && Position < Length; read++, Position++)
            {
                buffer[offset + read] = Position >= endOffset ? end[Position - endOffset] : Position < start.Length ? start[Position] : (byte)0;
            }

            return read;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            var position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => Position + offset,
                _ => Length + offset,
            };
            if (position < 0) throw new IOException("Seek before the start");
            return Position = position;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
