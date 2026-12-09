using PitCrewSharp.Core.Models;

namespace PitCrewSharp.Core.SharedMemory;

/// <summary>
/// Interface for game telemetry readers.
/// Allows switching between different sim racing games (AMS2, AC, BeamNG, etc.)
/// </summary>
public interface ITelemetryReader : IDisposable
{
    /// <summary>
    /// Whether the reader is currently connected to the game's shared memory / data source
    /// </summary>
    bool IsConnected { get; }

    /// <summary>
    /// Fired when connection status changes (connected/disconnected)
    /// </summary>
    event EventHandler<bool>? ConnectionChanged;

    /// <summary>
    /// Try to connect to the game's data source (shared memory, UDP, etc.)
    /// </summary>
    bool TryConnect();

    /// <summary>
    /// Disconnect from the game's data source
    /// </summary>
    void Disconnect();

    /// <summary>
    /// Read current telemetry data from the game.
    /// Returns null if not connected or data unavailable.
    /// Handles stale data detection and auto-disconnect internally.
    /// </summary>
    TelemetryData? ReadTelemetry();

    /// <summary>
    /// Display name of the game (e.g. "Automobilista 2", "Assetto Corsa")
    /// </summary>
    string GameName { get; }
}

/// <summary>
/// Supported sim racing games
/// </summary>
public enum SimGame
{
    AMS2,
    AssettoCorsaOG,
    LeMansUltimate,
    BeamNG,
}
