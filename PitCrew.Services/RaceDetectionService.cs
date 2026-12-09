using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using PitCrewSharp.Core.Models;

namespace PitCrewSharp.Services
{
    public class RaceUser
    {
        public int UserId { get; set; }
        public string AmsName { get; set; } = "";
        public string Username { get; set; } = "";
    }

    public class RaceDetectionResult
    {
        public List<RaceUser> PitCrewUsers { get; set; } = new();
        public int? RaceChannelId { get; set; }
    }

    /// <summary>
    /// Detects PitCrew users in the same online session, whatever the game: by the names in the field (AMS2, LMU,
    /// RaceRoom) and by the server's lobby id (LMU's server, Assetto Corsa's race.ini). See Core's OnlineLobby for what each
    /// game gives. Called from the telemetry loop; talks to the server at most every 5 s on a change and every 15 s
    /// otherwise, so the server always has a fresh report (it only matches reports of the last 30 s): a driver who joined
    /// later was never found before, because the others only reported again when their field changed.
    /// </summary>
    public class RaceDetectionService : IDisposable
    {
        public const int HeartbeatSeconds = 15;

        private PitCrewApiClient? _apiClient;
        private string _lastTrack = "";
        private string[] _lastParticipants = Array.Empty<string>();
        private DateTime _lastCheck = DateTime.MinValue;
        private DateTime _lastReport = DateTime.MinValue;
        private bool _isInRace;
        private int _checkIntervalSeconds = 5;

        /// <summary>The clock (a test sets its own).</summary>
        public Func<DateTime> Now { get; set; } = () => DateTime.Now;

        /// <summary>
        /// The online server of the session when the frames do not carry one (<see cref="TelemetryData.OnlineLobbyId"/>):
        /// Assetto Corsa's race.ini (AcOnlineLobby), read once at the session start.
        /// </summary>
        public string? OnlineLobby { get; set; }
        private string? _lastLobby;
        public List<RaceUser> DetectedPitCrewUsers { get; private set; } = new();
        public int? ActiveRaceChannelId { get; private set; }

        /// <summary>Fired when PitCrew users are detected in the same race</summary>
        public event EventHandler<RaceDetectionResult>? OnPitCrewUsersDetected;

        /// <summary>Fired when a race channel becomes available</summary>
        public event EventHandler<int>? OnRaceChannelAvailable;

        /// <summary>Fired when the race ends (no more active participants)</summary>
        public event EventHandler? OnRaceEnded;

        public void Initialize(PitCrewApiClient apiClient)
        {
            _apiClient = apiClient;
        }

        /// <summary>
        /// Called from the telemetry timer (every 50ms).
        /// Internally throttles to check every 5 seconds.
        /// </summary>
        public void UpdateParticipants(TelemetryData? data)
        {
            if (_apiClient == null || data == null) return;

            // The names in the field (two or more: one is the player) and the server, when the game tells either.
            var names = data.Participants?
                .Where(p => p.IsActive && !string.IsNullOrWhiteSpace(p.Name))
                .Select(p => p.Name)
                .ToArray() ?? Array.Empty<string>();
            if (names.Length < 2) names = Array.Empty<string>();
            var lobby = string.IsNullOrEmpty(data.OnlineLobbyId) ? OnlineLobby : data.OnlineLobbyId;
            if (string.IsNullOrEmpty(lobby)) lobby = null;

            if (names.Length == 0 && lobby == null)
            {
                // Not in a multiplayer session
                if (_isInRace)
                {
                    _isInRace = false;
                    DetectedPitCrewUsers.Clear();
                    ActiveRaceChannelId = null;
                    _ = ClearRacePresenceAsync();
                    OnRaceEnded?.Invoke(this, EventArgs.Empty);
                }
                return;
            }

            var now = Now();
            if ((now - _lastCheck).TotalSeconds < _checkIntervalSeconds) return;
            _lastCheck = now;

            var trackName = data.TrackName ?? "";
            bool changed = !_isInRace || trackName != _lastTrack || lobby != _lastLobby || !names.SequenceEqual(_lastParticipants);
            if (!changed && (now - _lastReport).TotalSeconds < HeartbeatSeconds) return;

            _lastTrack = trackName;
            _lastParticipants = names;
            _lastLobby = lobby;
            _lastReport = now;
            _isInRace = true;

            // Fire and forget — don't block telemetry timer
            _ = CheckRacePresenceAsync(data.PlayerName ?? "", trackName, data.SessionState.ToString(), names, lobby);
        }

        private async Task CheckRacePresenceAsync(string playerName, string trackName,
            string sessionType, string[] participantNames, string? lobbyId = null)
        {
            try
            {
                var result = await _apiClient!.UpdateRacePresenceAsync(
                    playerName, trackName, sessionType, participantNames, lobbyId);

                if (result != null)
                {
                    DetectedPitCrewUsers = result.PitCrewUsers;

                    if (result.RaceChannelId.HasValue)
                    {
                        if (ActiveRaceChannelId != result.RaceChannelId)
                        {
                            ActiveRaceChannelId = result.RaceChannelId;
                            OnRaceChannelAvailable?.Invoke(this, result.RaceChannelId.Value);
                        }
                    }

                    if (result.PitCrewUsers.Count > 0)
                    {
                        OnPitCrewUsersDetected?.Invoke(this, result);
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"RaceDetection: Check failed: {ex.Message}");
            }
        }

        private async Task ClearRacePresenceAsync()
        {
            try
            {
                await _apiClient!.ClearRacePresenceAsync();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"RaceDetection: Clear failed: {ex.Message}");
            }
        }

        public void Dispose()
        {
            if (_isInRace)
            {
                _ = ClearRacePresenceAsync();
            }
        }
    }
}
