using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;

namespace PitCrewSharp.Services;

/// <summary>Private framed pipe to one owned native process. A timeout retires that process, never SteamVR.</summary>
public sealed class LinuxVrProcessBackend : ILinuxVrBackend
{
    private const uint Magic = 0x56524350, Version = 3;
    private readonly string _directory;
    private readonly TimeSpan _commandTimeout;
    private readonly SemaphoreSlim _io = new(1, 1);
    private readonly object _processGate = new();
    private Process? _process;
    private long _sequence;
    private volatile bool _disposed;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    public LinuxVrProcessBackend() : this(Path.Combine(AppContext.BaseDirectory, "vr")) { }
    public LinuxVrProcessBackend(string helperDirectory, TimeSpan? commandTimeout = null)
    {
        _directory = Path.GetFullPath(helperDirectory);
        _commandTimeout = commandTimeout ?? TimeSpan.FromSeconds(3);
    }
    public string ClientLibraryPath => Path.Combine(_directory, "libopenvr_api.so");
    public int? ProcessId { get { lock (_processGate) { try { return _process?.Id; } catch { return null; } } } }

    public async Task StartAsync(LinuxVrOverlayOptions options, long generation, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!OperatingSystem.IsLinux()) throw new LinuxVrException(LinuxVrStatusKind.RuntimeUnavailable, 0, "OpenVR backend requires Linux.");
        await Task.Run(Abort, cancellationToken).ConfigureAwait(false);
        string helper = Path.Combine(_directory, "pitcrew-vr-host");
        if (!File.Exists(helper) || !File.Exists(ClientLibraryPath))
            throw new LinuxVrException(LinuxVrStatusKind.RuntimeUnavailable, 0, "The packaged OpenVR client or native host is missing.");
        cancellationToken.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(helper)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = _directory
        };
        start.ArgumentList.Add("--stdio");
        var process = Process.Start(start) ?? throw new IOException("Cannot start the owned OpenVR host.");
        lock (_processGate)
        {
            if (_disposed) { try { process.Kill(); } catch { } process.Dispose(); throw new ObjectDisposedException(nameof(LinuxVrProcessBackend)); }
            _process = process;
        }
        _ = DrainDiagnosticsAsync(process); // Discard native diagnostics: keyboard text must never enter logs.
        try
        {
            await SendAsync(1, Options(options.Validated(), generation), default, cancellationToken, TimeSpan.FromSeconds(8), process).ConfigureAwait(false);
        }
        catch { Abort(process); throw; }
    }

    public async Task ApplyOptionsAsync(LinuxVrOverlayOptions options, CancellationToken cancellationToken) =>
        _ = await SendAsync(2, Options(options.Validated()), default, cancellationToken).ConfigureAwait(false);
    public async Task RecenterAsync(CancellationToken cancellationToken) =>
        _ = await SendAsync(3, default, default, cancellationToken).ConfigureAwait(false);
    public async Task ClearContentAsync(long generation, CancellationToken cancellationToken)
    {
        var payload = new byte[8]; BinaryPrimitives.WriteInt64LittleEndian(payload, generation);
        byte[] acknowledged = await SendAsync(4, payload, default, cancellationToken).ConfigureAwait(false);
        if (acknowledged.Length != 8 || BinaryPrimitives.ReadInt64LittleEndian(acknowledged) < generation)
        { Abort(); throw new InvalidDataException("Native VR clear did not acknowledge the content generation."); }
    }
    public async Task SubmitFrameAsync(bool dashboard, byte[] rgba, int width, int height, long generation, CancellationToken cancellationToken)
    {
        long logicalBytes = (long)width * height * 4;
        if (width <= 0 || height <= 0 || width > 4096 || height > 4096 || logicalBytes > 16 * 1024 * 1024 ||
            rgba.LongLength < logicalBytes) throw new ArgumentOutOfRangeException(nameof(width));
        var prefix = new byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(prefix, generation);
        BinaryPrimitives.WriteInt32LittleEndian(prefix.AsSpan(8), width); BinaryPrimitives.WriteInt32LittleEndian(prefix.AsSpan(12), height);
        _ = await SendAsync(dashboard ? 6u : 5u, prefix, rgba.AsMemory(0, (int)logicalBytes), cancellationToken).ConfigureAwait(false);
    }
    public async Task ShowKeyboardAsync(string initial, bool password, bool multiline, int maxLength, long generation, CancellationToken cancellationToken, long requestId = 0)
    {
        if (maxLength is < 1 or > 8192 || initial.Length > maxLength || initial.Contains('\0') || requestId < 0) throw new ArgumentOutOfRangeException(nameof(maxLength));
        byte[] text;
        try { text = Utf8.GetBytes(initial); }
        catch (EncoderFallbackException) { throw new InvalidDataException("Invalid VR keyboard input encoding."); }
        try
        {
            var prefix = new byte[28];
            BinaryPrimitives.WriteInt64LittleEndian(prefix, generation);
            BinaryPrimitives.WriteInt64LittleEndian(prefix.AsSpan(8), requestId);
            BinaryPrimitives.WriteUInt32LittleEndian(prefix.AsSpan(16), (password ? 1u : 0u) | (multiline ? 2u : 0u));
            BinaryPrimitives.WriteInt32LittleEndian(prefix.AsSpan(20), maxLength); BinaryPrimitives.WriteInt32LittleEndian(prefix.AsSpan(24), text.Length);
            _ = await SendAsync(8, prefix, text, cancellationToken).ConfigureAwait(false);
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(text); }
    }
    public async Task CancelKeyboardAsync(long generation, long requestId, CancellationToken cancellationToken)
    {
        if (generation < 1 || requestId < 0) throw new ArgumentOutOfRangeException(nameof(requestId));
        var payload = new byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(payload, generation);
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(8), requestId);
        _ = await SendAsync(10, payload, default, cancellationToken).ConfigureAwait(false);
    }
    public async Task<LinuxVrBackendEvents> PollAsync(CancellationToken cancellationToken)
    {
        Process? source; lock (_processGate) source = _process;
        if (source == null) throw new IOException("No owned OpenVR host is available to poll.");
        try
        {
            byte[] payload = await SendAsync(7, default, default, cancellationToken, expected: source).ConfigureAwait(false);
            using var reader = new BinaryReader(new MemoryStream(payload), Utf8);
            uint flags = reader.ReadUInt32(), count = reader.ReadUInt32();
            if (count > 128) throw new InvalidDataException("OpenVR event packet exceeds the event bound.");
            var input = new List<LinuxVrDashboardInput>(); var keyboard = new List<LinuxVrKeyboardResult>();
            for (uint i = 0; i < count; i++)
            {
                uint kind = reader.ReadUInt32(); long generation = reader.ReadInt64(), requestId = reader.ReadInt64();
                float x = reader.ReadSingle(), y = reader.ReadSingle(), scroll = reader.ReadSingle();
                int width = reader.ReadInt32(), height = reader.ReadInt32();
                int length = reader.ReadInt32();
                if (length is < 0 or > 32768 || length > reader.BaseStream.Length - reader.BaseStream.Position || width is < 0 or > 4096 || height is < 0 or > 4096) throw new InvalidDataException("Invalid bounded VR event payload.");
                string text = Utf8.GetString(reader.ReadBytes(length));
                if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(scroll)) throw new InvalidDataException("Non-finite VR input coordinate.");
                if (kind is >= 1 and <= 5) input.Add(new((LinuxVrDashboardInputKind)(kind - 1), x, y, scroll, generation, width, height));
                else if (kind is 10 or 11) keyboard.Add(new(text, generation, kind == 11, requestId));
                else throw new InvalidDataException("Unknown native VR event kind.");
            }
            if (reader.BaseStream.Position != reader.BaseStream.Length) throw new InvalidDataException("Unexpected trailing VR event data.");
            return new((flags & 1) != 0, (flags & 2) != 0, (flags & 4) != 0, (flags & 8) != 0, input, keyboard);
        }
        catch (DecoderFallbackException) { Abort(source); throw new InvalidDataException("Invalid VR keyboard text encoding."); }
        catch { Abort(source); throw; }
    }
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Process? process; lock (_processGate) process = _process;
        if (process == null) return;
        try
        {
            _ = await SendAsync(9, default, default, cancellationToken, expected: process).ConfigureAwait(false);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { Abort(process); }
    }

    private async Task<byte[]> SendAsync(uint command, ReadOnlyMemory<byte> prefix, ReadOnlyMemory<byte> data,
        CancellationToken cancellationToken, TimeSpan? timeout = null, Process? expected = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout ?? _commandTimeout);
        await _io.WaitAsync(deadline.Token).ConfigureAwait(false);
        Process? process = null;
        try
        {
            lock (_processGate) process = _process;
            if (expected != null && !ReferenceEquals(process, expected)) { process = null; throw new IOException("This OpenVR host generation has already retired."); }
            if (process == null || process.HasExited) throw new IOException("The owned OpenVR host is no longer running.");
            ulong sequence = (ulong)Interlocked.Increment(ref _sequence);
            var header = new byte[24];
            BinaryPrimitives.WriteUInt32LittleEndian(header, Magic); BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), Version);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), command);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), checked(prefix.Length + data.Length));
            BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(16), sequence);
            var output = process.StandardInput.BaseStream; var input = process.StandardOutput.BaseStream;
            await output.WriteAsync(header, deadline.Token).ConfigureAwait(false);
            await output.WriteAsync(prefix, deadline.Token).ConfigureAwait(false);
            await output.WriteAsync(data, deadline.Token).ConfigureAwait(false);
            await output.FlushAsync(deadline.Token).ConfigureAwait(false);
            await input.ReadExactlyAsync(header, deadline.Token).ConfigureAwait(false);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12));
            if (BinaryPrimitives.ReadUInt32LittleEndian(header) != Magic || BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4)) != Version ||
                BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8)) != (command | 0x80000000) || BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(16)) != sequence || size is < 12 or > 256 * 1024)
                throw new InvalidDataException("Invalid native VR protocol response.");
            byte[] response = new byte[size]; await input.ReadExactlyAsync(response, deadline.Token).ConfigureAwait(false);
            int error = BinaryPrimitives.ReadInt32LittleEndian(response), nativeError = BinaryPrimitives.ReadInt32LittleEndian(response.AsSpan(4));
            uint messageLength = BinaryPrimitives.ReadUInt32LittleEndian(response.AsSpan(8));
            if (messageLength > 4096 || messageLength > response.Length - 12) throw new InvalidDataException("Invalid native VR error length.");
            if (error is -108 or -107)
                throw new LinuxVrException(LinuxVrStatusKind.Active, error, error == -108 ? "VR texture upload is still busy." : "VR request was retired.");
            if (error != 0)
            {
                var kind = error switch { -100 => LinuxVrStatusKind.RuntimeUnavailable, -101 => LinuxVrStatusKind.HeadsetUnavailable, -102 => LinuxVrStatusKind.DisplayUnavailable, _ => LinuxVrStatusKind.Error };
                throw new LinuxVrException(kind, nativeError, Utf8.GetString(response, 12, (int)messageLength));
            }
            return response.AsSpan(12 + (int)messageLength).ToArray();
        }
        catch (LinuxVrException) { throw; }
        catch { if (process != null) Abort(process); throw; }
        finally { _io.Release(); }
    }
    private static byte[] Options(LinuxVrOverlayOptions options, long? generation = null)
    {
        using var stream = new MemoryStream(); using var writer = new BinaryWriter(stream);
        if (generation.HasValue) writer.Write(generation.Value);
        writer.Write(options.HudWidthMeters); writer.Write(options.HudDistance); writer.Write(options.HudHeightOffset);
        writer.Write(options.HudAlpha); writer.Write(options.DashboardWidthMeters);
        writer.Write((options.WorldLocked ? 1u : 0u) | (options.HudVisible ? 2u : 0u) | (options.DashboardEnabled ? 4u : 0u));
        return stream.ToArray();
    }
    private static async Task DrainDiagnosticsAsync(Process process)
    {
        try { var buffer = new char[1024]; while (await process.StandardError.ReadAsync(buffer).ConfigureAwait(false) > 0) { } }
        catch { }
    }
    public void Abort() => Abort(null);
    private void Abort(Process? expected)
    {
        Process? process;
        lock (_processGate)
        {
            process = _process;
            if (process == null || (expected != null && !ReferenceEquals(expected, process))) return;
            _process = null;
        }
        try { if (!process.HasExited) process.Kill(entireProcessTree: false); } catch { }
        try { process.WaitForExit(1000); } catch { }
        process.Dispose();
    }
    public async ValueTask DisposeAsync() { _disposed = true; await Task.Run(Abort).ConfigureAwait(false); }
}
