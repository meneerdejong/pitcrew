using System.Collections.Concurrent;
using PitCrewSharp.Services;

namespace PitCrewSharp.LinuxApp;

/// <summary>Explicit transport fixture used only by --smoke-test. It never loads OpenVR or a native process.</summary>
internal sealed class SmokeVrBackend : ILinuxVrBackend
{
    internal readonly ConcurrentQueue<LinuxVrDashboardInput> Input = new();
    internal readonly ConcurrentQueue<LinuxVrKeyboardResult> Keyboard = new();
    internal volatile int HudFrames, DashboardFrames, Clears;
    internal long LastDashboardGeneration, LastKeyboardRequest, LastCanceledKeyboard;
    internal string LastKeyboardInitial = "";
    internal bool LastKeyboardPassword, Disposed;
    private bool _dashboard = true;
    public string ClientLibraryPath => "fake-ui-transport";
    public Task StartAsync(LinuxVrOverlayOptions options, long generation, CancellationToken cancellationToken)
    { _dashboard = options.DashboardEnabled; return Task.CompletedTask; }
    public Task ApplyOptionsAsync(LinuxVrOverlayOptions options, CancellationToken cancellationToken)
    { _dashboard = options.DashboardEnabled; return Task.CompletedTask; }
    public Task RecenterAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task ClearContentAsync(long generation, CancellationToken cancellationToken)
    { Interlocked.Increment(ref Clears); LastDashboardGeneration = 0; return Task.CompletedTask; }
    public Task SubmitFrameAsync(bool dashboard, byte[] rgba, int width, int height, long generation, CancellationToken cancellationToken)
    {
        if (dashboard) { Interlocked.Increment(ref DashboardFrames); Interlocked.Exchange(ref LastDashboardGeneration, generation); }
        else Interlocked.Increment(ref HudFrames);
        return Task.CompletedTask;
    }
    public Task ShowKeyboardAsync(string initial, bool password, bool multiline, int maxLength, long generation,
        CancellationToken cancellationToken, long requestId = 0)
    { LastKeyboardInitial = initial; LastKeyboardPassword = password; Interlocked.Exchange(ref LastKeyboardRequest, requestId); return Task.CompletedTask; }
    public Task CancelKeyboardAsync(long generation, long requestId, CancellationToken cancellationToken)
    { Interlocked.Exchange(ref LastCanceledKeyboard, requestId); return Task.CompletedTask; }
    public Task<LinuxVrBackendEvents> PollAsync(CancellationToken cancellationToken)
    {
        var input = new List<LinuxVrDashboardInput>(); var keyboard = new List<LinuxVrKeyboardResult>();
        while (Input.TryDequeue(out var pointer)) input.Add(pointer);
        while (Keyboard.TryDequeue(out var text)) keyboard.Add(text);
        return Task.FromResult(new LinuxVrBackendEvents(true, _dashboard, _dashboard, false, input, keyboard));
    }
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public void Abort() { }
    public ValueTask DisposeAsync() { Disposed = true; LastKeyboardInitial = ""; return ValueTask.CompletedTask; }
}
