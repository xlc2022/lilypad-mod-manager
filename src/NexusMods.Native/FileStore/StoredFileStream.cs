using System.Runtime.InteropServices;

namespace NexusMods.Native.FileStore;

/// <summary>
/// A file of the <see cref="NativeFileStore"/>, decompressed as it is read.
/// </summary>
internal sealed unsafe class StoredFileStream(LpFileStream* stream, long length) : Stream
{
    private readonly Handle _handle = new(stream);
    private readonly Lock _lock = new();
    private long _position;

    /// <summary>
    /// Closes the archive even if the stream is never disposed.
    /// </summary>
    private sealed class Handle : SafeHandle
    {
        public Handle(LpFileStream* stream) : base(IntPtr.Zero, ownsHandle: true) => SetHandle((nint)stream);

        public LpFileStream* Pointer => (LpFileStream*)handle;

        public override bool IsInvalid => handle == IntPtr.Zero;

        protected override bool ReleaseHandle()
        {
            NativeMethods.lp_store_stream_close((LpFileStream*)handle);
            return true;
        }
    }

    public override bool CanRead => !_handle.IsClosed;
    public override bool CanSeek => !_handle.IsClosed;
    public override bool CanWrite => false;
    public override long Length => length;

    public override long Position
    {
        get => _position;
        set => Seek(value, SeekOrigin.Begin);
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_handle.IsClosed, this);
            if (buffer.IsEmpty || _position >= length) return 0;

            nuint read;
            LpBuffer output;
            int code;
            fixed (byte* pointer = buffer)
                code = NativeMethods.lp_store_stream_read(_handle.Pointer, (ulong)_position, pointer, (nuint)buffer.Length, &read, &output);
            LilypadCore.TakeResult(code, output, CancellationToken.None, LilypadCore.ToArray);

            _position += (long)read;
            return (int)read;
        }
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        var position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin), origin, null),
        };
        if (position < 0) throw new IOException("Can't move before the start of the file");
        return _position = position;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            // Not while another thread is reading
            lock (_lock) _handle.Dispose();
        }

        base.Dispose(disposing);
    }
}
