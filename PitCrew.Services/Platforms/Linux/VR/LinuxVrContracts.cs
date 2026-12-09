namespace PitCrewSharp.Services;

public enum LinuxVrStatusKind { Stopped, Starting, RuntimeUnavailable, HeadsetUnavailable, DisplayUnavailable, Active, Error }
public sealed record LinuxVrStatus(LinuxVrStatusKind Kind, string Message = "", int NativeError = 0,
    string ClientLibraryPath = "", bool CompositorConnected = false, string TextureTransport = "OpenGL");

public sealed record LinuxVrOverlayOptions
{
    public float HudWidthMeters { get; init; } = .8f;
    public float HudDistance { get; init; } = 2f;
    public float HudHeightOffset { get; init; } = -.3f;
    public float HudAlpha { get; init; } = .8f;
    public bool WorldLocked { get; init; } = true;
    public bool HudVisible { get; init; } = true;
    public float DashboardWidthMeters { get; init; } = 1.5f;
    public bool DashboardEnabled { get; init; } = true;

    public LinuxVrOverlayOptions Validated() => this with
    {
        HudWidthMeters = Finite(HudWidthMeters, .8f, .1f, 5f),
        HudDistance = Finite(HudDistance, 2f, .3f, 5f),
        HudHeightOffset = Finite(HudHeightOffset, -.3f, -2f, 2f),
        HudAlpha = Finite(HudAlpha, .8f, 0f, 1f),
        DashboardWidthMeters = Finite(DashboardWidthMeters, 1.5f, .2f, 5f)
    };
    private static float Finite(float value, float fallback, float minimum, float maximum) =>
        Math.Clamp(float.IsFinite(value) ? value : fallback, minimum, maximum);
}

public enum LinuxVrDashboardInputKind { Move, Down, Up, Scroll, Leave }
/// <summary>Texture pixels from the top left. Consumers reject events from a previous ContentGeneration.</summary>
public readonly record struct LinuxVrDashboardInput(LinuxVrDashboardInputKind Kind, float X, float Y,
    float ScrollDelta, long Generation, int Width = 0, int Height = 0);
public readonly record struct LinuxVrKeyboardResult(string Text, long Generation, bool Canceled, long RequestId = 0);
public readonly record struct LinuxVrDashboardFrameSubmitted(long Generation, int Width, int Height, long LayoutRevision);

/// <summary>Runtime-independent seam for protocol/lifecycle tests. Production uses its own native OpenVR process.</summary>
public interface ILinuxVrBackend : IAsyncDisposable
{
    string ClientLibraryPath { get; }
    Task StartAsync(LinuxVrOverlayOptions options, long generation, CancellationToken cancellationToken);
    Task ApplyOptionsAsync(LinuxVrOverlayOptions options, CancellationToken cancellationToken);
    Task RecenterAsync(CancellationToken cancellationToken);
    Task ClearContentAsync(long generation, CancellationToken cancellationToken);
    /// <summary>Borrowed pooled buffer. Read only width*height*4 bytes and finish reading before the returned task completes.</summary>
    Task SubmitFrameAsync(bool dashboard, byte[] rgba, int width, int height, long generation, CancellationToken cancellationToken);
    Task ShowKeyboardAsync(string initial, bool password, bool multiline, int maxLength, long generation, CancellationToken cancellationToken, long requestId = 0);
    Task CancelKeyboardAsync(long generation, long requestId, CancellationToken cancellationToken) => Task.CompletedTask;
    Task<LinuxVrBackendEvents> PollAsync(CancellationToken cancellationToken);
    Task StopAsync(CancellationToken cancellationToken);
    /// <summary>Immediately retire this instance's own process/session after a timeout; never touch SteamVR processes.</summary>
    void Abort();
}

public sealed record LinuxVrBackendEvents(bool HudActive, bool DashboardActive, bool DashboardShown,
    bool QuitRequested, IReadOnlyList<LinuxVrDashboardInput> Input, IReadOnlyList<LinuxVrKeyboardResult> Keyboard);

public sealed class LinuxVrException(LinuxVrStatusKind kind, int nativeError, string message) : Exception(message)
{
    public LinuxVrStatusKind Kind { get; } = kind;
    public int NativeError { get; } = nativeError;
}
