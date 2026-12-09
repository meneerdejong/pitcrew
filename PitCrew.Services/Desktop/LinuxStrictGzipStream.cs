using System.Runtime.InteropServices;

namespace PitCrewSharp.Services.Desktop;

/// <summary>
/// Bounded-buffer, single-member gzip decoder. zlib must reach Z_STREAM_END (including CRC and
/// length trailer); truncated input, concatenated members and any trailing bytes are rejected.
/// Linux x86-64 only: the z_stream layout below follows the platform's LP64 zlib ABI.
/// </summary>
internal sealed class LinuxStrictGzipStream : Stream
{
    [StructLayout(LayoutKind.Sequential)]
    private struct ZStream
    {
        public IntPtr NextIn; public uint AvailableIn; public ulong TotalIn;
        public IntPtr NextOut; public uint AvailableOut; public ulong TotalOut;
        public IntPtr Message, State, Allocate, Free, Opaque;
        public int DataType; public ulong Adler, Reserved;
    }
    [DllImport("libz.so.1", EntryPoint = "zlibVersion", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ZlibVersion();
    [DllImport("libz.so.1", EntryPoint = "inflateInit2_", CallingConvention = CallingConvention.Cdecl)]
    private static extern int InflateInit(IntPtr stream, int windowBits, IntPtr version, int streamSize);
    [DllImport("libz.so.1", EntryPoint = "inflate", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Inflate(IntPtr stream, int flush);
    [DllImport("libz.so.1", EntryPoint = "inflateEnd", CallingConvention = CallingConvention.Cdecl)]
    private static extern int InflateEnd(IntPtr stream);

    private readonly Stream source;
    private readonly byte[] input = new byte[81920], output = new byte[81920];
    private GCHandle inputPin, outputPin;
    private ZStream state;
    private IntPtr nativeState;
    private bool initialized, finished, disposed, sourceEnded, faulted;

    internal LinuxStrictGzipStream(Stream source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("Strict gzip currently supports Linux x86-64 only");
        this.source = source;
        try
        {
            inputPin = GCHandle.Alloc(input, GCHandleType.Pinned);
            outputPin = GCHandle.Alloc(output, GCHandleType.Pinned);
            // zlib retains a pointer to z_stream in its internal state. A managed struct passed by
            // ref can move between calls, so the native structure must stay at one fixed address.
            nativeState = Marshal.AllocHGlobal(Marshal.SizeOf<ZStream>());
            Marshal.StructureToPtr(state, nativeState, false);
            int result = InflateInit(nativeState, 31, ZlibVersion(), Marshal.SizeOf<ZStream>());
            if (result != 0) throw new IOException("Cannot initialize strict gzip decoder (zlib " + result + ")");
            initialized = true;
            state = Marshal.PtrToStructure<ZStream>(nativeState);
        }
        catch
        {
            if (initialized) InflateEnd(nativeState);
            initialized = false; disposed = true;
            if (nativeState != IntPtr.Zero) Marshal.FreeHGlobal(nativeState);
            nativeState = IntPtr.Zero;
            if (inputPin.IsAllocated) inputPin.Free(); if (outputPin.IsAllocated) outputPin.Free();
            throw;
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (faulted) throw new InvalidDataException("Gzip decoder previously failed");
        try { return ReadCore(buffer); }
        catch { faulted = true; throw; }
    }
    private int ReadCore(Span<byte> buffer)
    {
        if (buffer.Length == 0 || finished) return 0;
        while (true)
        {
            if (state.AvailableIn == 0 && !sourceEnded)
            {
                int count = source.Read(input, 0, input.Length);
                if (count == 0) sourceEnded = true;
                else { state.NextIn = inputPin.AddrOfPinnedObject(); state.AvailableIn = (uint)count; }
            }
            int capacity = Math.Min(buffer.Length, output.Length);
            state.NextOut = outputPin.AddrOfPinnedObject(); state.AvailableOut = (uint)capacity;
            uint priorInput = state.AvailableIn;
            Marshal.StructureToPtr(state, nativeState, false);
            int result = Inflate(nativeState, 0); // Z_NO_FLUSH
            state = Marshal.PtrToStructure<ZStream>(nativeState);
            int written = capacity - checked((int)state.AvailableOut);
            if (result == 1) // Z_STREAM_END: zlib has checked the gzip CRC and size trailer.
            {
                if (state.AvailableIn != 0 || source.ReadByte() != -1)
                    throw new InvalidDataException("Multiple gzip members or trailing bytes are forbidden");
                finished = true;
            }
            else if (result != 0)
                throw new InvalidDataException("Invalid gzip stream or trailer (zlib " + result + ")");
            if (written > 0) { output.AsSpan(0, written).CopyTo(buffer); return written; }
            if (finished) return 0;
            if (state.AvailableIn == priorInput && (sourceEnded || state.AvailableIn != 0))
                throw new InvalidDataException("Gzip decoder made no progress");
        }
    }
    protected override void Dispose(bool disposing)
    {
        if (!disposed)
        {
            disposed = true;
            try { if (initialized) InflateEnd(nativeState); }
            finally
            {
                if (nativeState != IntPtr.Zero) Marshal.FreeHGlobal(nativeState);
                nativeState = IntPtr.Zero;
                if (inputPin.IsAllocated) inputPin.Free(); if (outputPin.IsAllocated) outputPin.Free();
            }
        }
        if (disposing) GC.SuppressFinalize(this);
        base.Dispose(disposing);
    }
    ~LinuxStrictGzipStream() => Dispose(false);
    public override bool CanRead => !disposed; public override bool CanSeek => false; public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { } public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException(); public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
}
