using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using PitCrewSharp.Core.Models;
using SIPSorcery.Net;

namespace PitCrewSharp.Services
{
    public enum AudioMode
    {
        Mute,
        PushToTalk,
        OpenMic
    }

    public class VoicePeerInfo
    {
        public int UserId { get; set; }
        public string Username { get; set; } = "";
        public bool IsTalking { get; set; }
        public bool IsMuted { get; set; }
        public bool IsConnected { get; set; }
        /// <summary>In the open room (race room, lobby, a room of a player's own) and/or in the team room with us.</summary>
        public bool InRoom { get; set; }
        public bool InTeamRoom { get; set; }
        /// <summary>This driver muted them here: their voice is not played (VoiceChatManager.SetPeerMuted).</summary>
        public bool MutedByMe { get; set; }
    }

    /// <summary>
    /// Which room push-to-talk talks to (10 November 2026, the owner: the race room and the team room as routes of their own).
    /// Any: the open room, else the team room (how it was, one room at a time). None: the button is for something else (the
    /// coaches, a note): nothing goes to the voice chat.
    /// </summary>
    public enum VoiceTalkTarget { Any, Room, Team, None }

    /// <summary>
    /// Central orchestrator for all voice chat functionality.
    /// Manages audio capture, playback, PTT, signaling, WebRTC peers, and race detection.
    /// Instantiated in MainWindow like other services.
    /// </summary>
    public class VoiceChatManager : IDisposable
    {
        // Sub-services
        private readonly AudioCaptureService _capture;
        private readonly AudioPlaybackService _playback;
        private readonly PushToTalkService _ptt;
        private readonly SignalingService _signaling;
        private readonly RaceDetectionService _raceDetection;
        private readonly Dictionary<int, WebRtcPeerService> _peers = new();
        /// <summary>Who is in each room we are in: channel → (userId → name). One WebRTC connection per player, whatever
        /// rooms they share with us; it closes when they are in none of them any more. Under the _peers lock.</summary>
        private readonly Dictionary<int, Dictionary<int, string>> _members = new();
        private readonly HashSet<int> _mutedPeers = new();

        private PitCrewApiClient? _apiClient;
        private List<RTCIceServer> _iceServers = new();
        // Two rooms at once since 10 November 2026: the open room (race room, lobby, a room of a player's own) and the team
        // room. Both are heard; push-to-talk talks to the one TalkTarget names.
        private int? _roomChannelId;
        private int? _teamChannelId;
        private AudioMode _audioMode = AudioMode.PushToTalk;
        private bool _isMuted;
        private bool _isTalking; // Controls actual audio transmission (PTT gate)
        private bool _initialized;
        private readonly SemaphoreSlim _identityGate = new(1, 1);
        private long _identityGeneration;
        private string? _connectedToken;

        // Public state
        private bool IdentityCurrent => _apiClient?.IsLoggedIn == true && _connectedToken != null && _connectedToken == _apiClient.AuthToken;
        public bool IsConnected => _signaling.IsConnected && IdentityCurrent;
        /// <summary>A room we are in: the open room, else the team room.</summary>
        public int? CurrentChannelId => _roomChannelId ?? _teamChannelId;

        /// <summary>The name of <see cref="CurrentChannelId"/> as the list showed it (null when joined by id only, the race room).</summary>
        public string? CurrentChannelName => _roomChannelId.HasValue ? RoomChannelName : TeamChannelName;

        public int? RoomChannelId => _roomChannelId;
        public int? TeamChannelId => _teamChannelId;
        public string? RoomChannelName { get; private set; }
        public string? TeamChannelName { get; private set; }

        /// <summary>In a team room (a room with a password). With <see cref="SingleRoom"/> it is the only room.</summary>
        public bool InTeamRoom => _teamChannelId.HasValue;

        /// <summary>
        /// One room at a time, as before 10 November 2026: joining a room leaves the other one (PitCrew on Linux). The
        /// Windows app turns it off and stays in its team room while it is in the race room.
        /// </summary>
        public bool SingleRoom { get; set; } = true;

        /// <summary>Where push-to-talk talks to (the voice route chosen in the Sound tab).</summary>
        public VoiceTalkTarget TalkTarget
        {
            get => _talkTarget;
            set
            {
                if (_talkTarget == value) return;
                _talkTarget = value;
                Log($"talks to {value}");
                // Open mic or a held button: what the others see follows at once
                BroadcastAudioState(_isTalking);
            }
        }
        private volatile VoiceTalkTarget _talkTarget = VoiceTalkTarget.Any;

        /// <summary>The room push-to-talk talks to now, or null (not in it, or the button is for something else).</summary>
        public int? TalkChannelId => ChannelFor(_talkTarget);

        private int? ChannelFor(VoiceTalkTarget target) => target switch
        {
            VoiceTalkTarget.Room => _roomChannelId,
            VoiceTalkTarget.Team => _teamChannelId,
            VoiceTalkTarget.Any => _roomChannelId ?? _teamChannelId,
            _ => null,
        };

        /// <summary>Where the microphone goes: the button's room; with open mic the open room when the button is for
        /// something else (open mic means the others always hear you).</summary>
        private int? SendChannelId => _audioMode == AudioMode.OpenMic ? TalkChannelId ?? _roomChannelId ?? _teamChannelId : TalkChannelId;

        private bool InAnyRoom => _roomChannelId.HasValue || _teamChannelId.HasValue;

        /// <summary>Muted here: that player's voice is not played. Kept by the app (a setting), given back at start.</summary>
        public void SetPeerMuted(int userId, bool muted)
        {
            lock (_peers) { if (muted) _mutedPeers.Add(userId); else _mutedPeers.Remove(userId); }
            Log($"{(muted ? "muted" : "unmuted")} player {userId} here");
        }

        public bool IsPeerMuted(int userId) { lock (_peers) return _mutedPeers.Contains(userId); }

        public List<int> MutedPeers { get { lock (_peers) return _mutedPeers.ToList(); } }
        public AudioMode CurrentAudioMode => _audioMode;
        public bool IsMuted => _isMuted;
        public AudioCaptureService Capture => _capture;
        public AudioPlaybackService Playback => _playback;
        public PushToTalkService Ptt => _ptt;
        public RaceDetectionService RaceDetection => _raceDetection;

        public List<VoicePeerInfo> ConnectedPeers
        {
            get
            {
                lock (_peers)
                {
                    // Everyone in a room with us, once, with the rooms they share with us and the WebRTC connection's state
                    var result = new Dictionary<int, VoicePeerInfo>();
                    foreach (var (channel, members) in _members)
                        foreach (var (userId, name) in members)
                        {
                            if (!result.TryGetValue(userId, out var info))
                            {
                                info = result[userId] = new VoicePeerInfo
                                {
                                    UserId = userId,
                                    Username = name,
                                    IsConnected = _peers.TryGetValue(userId, out var peer)
                                        && peer.ConnectionState == RTCPeerConnectionState.connected,
                                    MutedByMe = _mutedPeers.Contains(userId),
                                };
                            }
                            if (channel == _roomChannelId) info.InRoom = true;
                            if (channel == _teamChannelId) info.InTeamRoom = true;
                        }
                    return result.Values.ToList();
                }
            }
        }

        // Events for UI
        public event EventHandler<VoicePeerInfo>? OnPeerConnected;
        public event EventHandler<int>? OnPeerDisconnected;
        public event EventHandler<AudioStateEventArgs>? OnPeerAudioStateChanged;
        public event EventHandler<int>? OnRaceChannelDetected;
        public event EventHandler<bool>? OnConnectionChanged;
        public event EventHandler<float>? OnMicLevelChanged;

        /// <summary>Push-to-talk went down while the microphone is muted: nobody hears it, so the window says so.</summary>
        public event EventHandler? OnPttWhileMuted;

        /// <summary>The server did not seat us in the room we joined (a team room without its password, a full room); the
        /// microphone is closed again.</summary>
        public event EventHandler<JoinRefusedEventArgs>? OnJoinRefused;

        /// <summary>The mute state or audio mode changed (the window's mute button follows it).</summary>
        public event EventHandler? OnAudioModeChanged;

        /// <summary>Chat pushed by the server: a new message, a player online or offline, and the connection coming back
        /// (then whatever came in meanwhile has to be fetched once).</summary>
        public event EventHandler<JsonElement>? OnChatMessage;
        public event EventHandler<JsonElement>? OnOwnChatMessage;
        public event EventHandler<(int UserId, bool Online)>? OnPresence;
        public event EventHandler<(string Kind, JsonElement Data)>? OnSocialPush;
        public event EventHandler? OnSignalingReconnected;

        private readonly HashSet<int> _heardFrom = new();   // peers whose first audio is in the log

        private static void Log(string text) =>
            AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] Voice: {text}{Environment.NewLine}");

        public VoiceChatManager()
        {
            _capture = new AudioCaptureService();
            _playback = new AudioPlaybackService();
            _ptt = new PushToTalkService();
            _signaling = new SignalingService();
            _raceDetection = new RaceDetectionService();
        }

        public void Initialize(PitCrewApiClient apiClient)
        {
            if (_initialized) return;
            _initialized = true;

            _apiClient = apiClient;
            apiClient.OnLoginStatusChanged += (_, loggedIn) => { if (!loggedIn) StopForIdentityChange(); };
            _raceDetection.Initialize(apiClient);
            _ptt.Initialize();

            // Wire up PTT events
            _ptt.OnPttStateChanged += (s, pressed) => PushToTalk(pressed, _noteButtonDown);

            // Wire up capture events
            _capture.OnAudioCaptured += (s, pcmData) =>
            {
                // Only send audio when actively talking (PTT pressed or OpenMic), and only to the room talked to
                if (!_isTalking || !IsConnected || SendChannelId is not int channel || _apiClient?.IsLoggedIn != true
                    || _connectedToken != _apiClient.AuthToken) return;

                lock (_peers)
                {
                    if (!_members.TryGetValue(channel, out var members)) return;
                    foreach (var userId in members.Keys)
                        if (_peers.TryGetValue(userId, out var peer)) peer.SendAudio(pcmData);
                }
            };

            _capture.OnLevelChanged += (s, level) =>
            {
                OnMicLevelChanged?.Invoke(this, level);
            };

            // Wire up signaling events
            _signaling.OnConnectionStateChanged += (s, connected) =>
            {
                if (!connected) PauseForDisconnect();
                OnConnectionChanged?.Invoke(this, connected);
            };

            _signaling.OnSessionRevoked += (_, _) =>
            {
                var revokedToken = _connectedToken;
                StopForIdentityChange();
                _apiClient?.InvalidateSession(revokedToken);
                _ = DisconnectSignalingAsync();
            };

            _signaling.OnReconnected += async (s, e) =>
            {
                OnSignalingReconnected?.Invoke(this, EventArgs.Empty);
                await RejoinAfterReconnectAsync();
            };
            _signaling.OnChatMessage += (s, e) => OnChatMessage?.Invoke(this, e);
            _signaling.OnOwnChatMessage += (s, e) => OnOwnChatMessage?.Invoke(this, e);
            _signaling.OnPresence += (s, e) => OnPresence?.Invoke(this, e);
            _signaling.OnSocialPush += (s, e) => OnSocialPush?.Invoke(this, e);

            _signaling.OnUserJoined += async (s, e) =>
            {
                await HandleUserJoinedAsync(e);
            };

            _signaling.OnUserLeft += (s, e) =>
            {
                HandleUserLeft(e);
            };

            _signaling.OnJoinRefused += async (s, e) =>
            {
                if (_roomChannelId != e.ChannelId && _teamChannelId != e.ChannelId) return;
                await LeaveChannelAsync(e.ChannelId);
                OnJoinRefused?.Invoke(this, e);
            };

            _signaling.OnOfferReceived += async (s, e) =>
            {
                await HandleOfferAsync(e);
            };

            _signaling.OnAnswerReceived += async (s, e) =>
            {
                await HandleAnswerAsync(e);
            };

            _signaling.OnIceCandidateReceived += (s, e) =>
            {
                HandleIceCandidate(e);
            };

            _signaling.OnAudioStateChanged += (s, e) =>
            {
                OnPeerAudioStateChanged?.Invoke(this, e);
            };

            // Wire up race detection
            _raceDetection.OnRaceChannelAvailable += (s, channelId) =>
            {
                OnRaceChannelDetected?.Invoke(this, channelId);
            };

            // Start PTT listening
            _ptt.StartListening();
        }

        public async Task ConnectSignalingAsync()
        {
            await _identityGate.WaitAsync();
            try
            {
            var generation = Interlocked.Read(ref _identityGeneration);
            if (_apiClient?.IsLoggedIn != true) return;
            var authToken = _apiClient.AuthToken;
            void CheckIdentity()
            {
                if (generation != Interlocked.Read(ref _identityGeneration) || !_apiClient.IsLoggedIn
                    || authToken != _apiClient.AuthToken) throw new OperationCanceledException("Voice identity changed");
            }
            if (_apiClient == null)
            {
                System.Diagnostics.Debug.WriteLine("VoiceChat: ConnectSignaling skipped - apiClient is null");
                throw new InvalidOperationException("Voice chat not initialized (apiClient is null)");
            }

            // A socket that dropped is reconnecting by itself: wait for it rather than open a second one next to it.
            if (await _signaling.WaitConnectedAsync(TimeSpan.FromSeconds(10)))
            { CheckIdentity(); return; }
            CheckIdentity();

            try
            {
                // Fetch ICE config
                System.Diagnostics.Debug.WriteLine("VoiceChat: Fetching ICE config...");
                var iceConfig = await _apiClient.GetIceConfigAsync();
                CheckIdentity();
                // Without STUN (or TURN) a peer only offers its own LAN address, and two drivers on different home networks never
                // connect. The log line said "using defaults" but the list stayed empty.
                _iceServers = iceConfig is { Count: > 0 } ? iceConfig : DefaultIceServers();
                AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] Voice: {(iceConfig is { Count: > 0 } ? "" : "no ICE config from the server, ")}"
                                   + $"{_iceServers.Count} ICE server(s): {string.Join(", ", _iceServers.Select(x => x.urls.Split('?')[0]))}{Environment.NewLine}");

                // Connect to signaling server — SocketIO runs on same host as API
                string rawUrl = _apiClient.BaseUrl?.Trim() ?? "";
                // Remove any trailing path like /api if present, but keep subdomain intact
                if (rawUrl.EndsWith("/api", StringComparison.OrdinalIgnoreCase))
                    rawUrl = rawUrl[..^4];
                // Ensure valid URI with scheme
                if (!rawUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    rawUrl = "https://" + rawUrl;
                string serverUrl = rawUrl.TrimEnd('/');
                string token = _apiClient.AuthToken ?? "";
                System.Diagnostics.Debug.WriteLine($"VoiceChat: Connecting signaling to '{serverUrl}' (from BaseUrl='{_apiClient.BaseUrl}')...");
                _connectedToken = token;
                await _signaling.ConnectAsync(serverUrl, token);
                CheckIdentity();
                System.Diagnostics.Debug.WriteLine($"VoiceChat: Signaling connected = {_signaling.IsConnected}");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"VoiceChat: Connect failed: {ex.Message}\n{ex.StackTrace}");
                throw; // Re-throw so caller can handle it
            }
            }
            finally { _identityGate.Release(); }
        }

        /// <summary>The public STUN servers the server itself falls back to when Cloudflare TURN does not answer.</summary>
        private static List<RTCIceServer> DefaultIceServers() => new()
        {
            new RTCIceServer { urls = "stun:stun.l.google.com:19302" },
            new RTCIceServer { urls = "stun:stun1.l.google.com:19302" },
        };

        private void PauseForDisconnect()
        {
            Interlocked.Increment(ref _identityGeneration);
            _isTalking = false;
            _capture.StopCapture();
            _playback.StopPlayback();
            List<WebRtcPeerService> peers;
            lock (_peers)
            {
                peers = _peers.Values.ToList();
                _peers.Clear();
                _members.Clear();
            }
            foreach (var peer in peers) try { peer.Dispose(); } catch { }
        }

        public void StopForIdentityChange()
        {
            Interlocked.Increment(ref _identityGeneration);
            _connectedToken = null;
            _isTalking = false;
            _roomChannelId = null;
            _teamChannelId = null;
            RoomChannelName = null;
            TeamChannelName = null;
            _capture.StopCapture();
            _playback.StopPlayback();
            List<WebRtcPeerService> peers;
            lock (_peers)
            {
                peers = _peers.Values.ToList();
                _peers.Clear();
                _members.Clear();
            }
            foreach (var peer in peers) try { peer.Dispose(); } catch { }
        }

        public async Task DisconnectSignalingAsync()
        {
            StopForIdentityChange();
            await _identityGate.WaitAsync();
            try
            {
            if (InAnyRoom)
            {
                await LeaveChannelAsync();
            }
            try
            {
                // Timeout to prevent freeze if server is unresponsive
                var disconnectTask = _signaling.DisconnectAsync();
                await Task.WhenAny(disconnectTask, Task.Delay(3000));

                // Observe any lingering exception to prevent UnobservedTaskException crash
                _ = disconnectTask.ContinueWith(t =>
                {
                    if (t.IsFaulted)
                        System.Diagnostics.Debug.WriteLine($"VoiceChat: Disconnect exception (observed): {t.Exception?.InnerException?.Message}");
                }, TaskContinuationOptions.OnlyOnFaulted);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"VoiceChat: Disconnect signaling error: {ex.Message}");
            }
            }
            finally { _identityGate.Release(); }
        }

        /// <summary>
        /// Into a room: a team room (with a password) as the team room, any other as the open room. Without
        /// <see cref="SingleRoom"/> the other one stays: in the race room and the team room at once.
        /// </summary>
        public async Task JoinChannelAsync(int channelId, string? name = null, bool teamRoom = false)
        {
            var generation = Interlocked.Read(ref _identityGeneration);
            // First the connection, then the microphone: a failed join must not leave the mic open.
            if (!_signaling.IsConnected || _apiClient?.IsLoggedIn != true || _connectedToken != _apiClient.AuthToken)
                throw new VoiceConnectException(Localization.L.Get("ui.voice.not_connected"));

            if (SingleRoom) await LeaveChannelAsync();
            else
            {
                // The room this one takes the place of, and the same room in the other place (a team room joined as the open one)
                var replaced = teamRoom ? _teamChannelId : _roomChannelId;
                if (replaced.HasValue && replaced != channelId) await LeaveChannelAsync(replaced.Value);
                var other = teamRoom ? _roomChannelId : _teamChannelId;
                if (other == channelId) await LeaveChannelAsync(channelId);
                if ((teamRoom ? _teamChannelId : _roomChannelId) == channelId) return;   // there already
            }
            if (!IsConnected || generation != Interlocked.Read(ref _identityGeneration))
                throw new OperationCanceledException("Voice identity changed");

            bool first = !InAnyRoom;
            if (teamRoom) { _teamChannelId = channelId; TeamChannelName = name; }
            else { _roomChannelId = channelId; RoomChannelName = name; }
            lock (_peers) _members[channelId] = new Dictionary<int, string>();

            if (first)
            {
                // Start audio capture and set initial talking state
                if (_audioMode != AudioMode.Mute)
                {
                    _capture.StartCapture();
                    if (_audioMode == AudioMode.OpenMic)
                        _isTalking = true;
                    else if (_audioMode == AudioMode.PushToTalk)
                        _isTalking = _ptt.IsPressed || _noteButtonDown;
                }
                else
                {
                    _isTalking = false;
                }

                // Start audio playback pipeline (Opus decode + NAudio output)
                _playback.StartPlayback();
            }

            // Join via signaling; if that fails, leave this room again (and close the microphone when it was the only one).
            try
            {
                Log($"join {(teamRoom ? "team room" : "room")} {channelId} ({(_isMuted || _audioMode == AudioMode.Mute ? "muted" : _audioMode.ToString())})");
                await _signaling.JoinChannelAsync(channelId);
                if (!IsConnected || generation != Interlocked.Read(ref _identityGeneration))
                    throw new OperationCanceledException("Voice identity changed");
            }
            catch
            {
                if (generation == Interlocked.Read(ref _identityGeneration)) await LeaveChannelAsync(channelId);
                throw;
            }
        }

        /// <summary>Out of every room.</summary>
        public async Task LeaveChannelAsync()
        {
            if (_teamChannelId is int team) await LeaveChannelAsync(team);
            if (_roomChannelId is int room) await LeaveChannelAsync(room);
        }

        /// <summary>Out of one room; the other one stays. The microphone and the speakers stop with the last one.</summary>
        public async Task LeaveChannelAsync(int channelId)
        {
            if (_roomChannelId != channelId && _teamChannelId != channelId) return;
            if (_roomChannelId == channelId) { _roomChannelId = null; RoomChannelName = null; }
            if (_teamChannelId == channelId) { _teamChannelId = null; TeamChannelName = null; }
            Log($"leave channel {channelId}");
            bool last = !InAnyRoom;
            if (last)
            {
                _isTalking = false;
                _capture.StopCapture();
                _playback.StopPlayback();
            }

            // The connections of players we share no room with any more; dispose OUTSIDE the lock to avoid a deadlock
            // when peer.Dispose() triggers events that need the lock
            List<WebRtcPeerService> peersToDispose = new();
            lock (_peers)
            {
                _members.Remove(channelId);
                foreach (var userId in _peers.Keys.ToList())
                    if (last || !_members.Values.Any(m => m.ContainsKey(userId)))
                    {
                        peersToDispose.Add(_peers[userId]);
                        _peers.Remove(userId);
                    }
                if (last) _members.Clear();
            }

            foreach (var peer in peersToDispose)
            {
                try { peer.Dispose(); } catch { }
                if (!last) OnPeerDisconnected?.Invoke(this, peer.RemoteUserId);
            }

            // Leave via signaling
            try
            {
                await _signaling.LeaveChannelAsync(channelId);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"VoiceChat: LeaveChannel signaling error: {ex.Message}");
            }
        }

        /// <summary>
        /// After the socket reconnected: the server no longer has us in the channel, and the others dropped their connection
        /// to us when we left. Close our side of every peer and join again; the join makes new offers both ways.
        /// </summary>
        private async Task RejoinAfterReconnectAsync()
        {
            if (!InAnyRoom || !IdentityCurrent) return;
            var generation = Interlocked.Read(ref _identityGeneration);
            var rooms = new[] { _roomChannelId, _teamChannelId }.Where(c => c.HasValue).Select(c => c!.Value).Distinct().ToList();
            List<WebRtcPeerService> stale;
            lock (_peers)
            {
                stale = new List<WebRtcPeerService>(_peers.Values);
                _peers.Clear();
                _members.Clear();
                foreach (var room in rooms) _members[room] = new Dictionary<int, string>();
                _heardFrom.Clear();
            }
            foreach (var peer in stale)
            {
                try { peer.Dispose(); } catch { }
                OnPeerDisconnected?.Invoke(this, peer.RemoteUserId);
            }
            foreach (var channelId in rooms)
            {
                try
                {
                    Log($"rejoin channel {channelId} after the reconnect");
                    await _signaling.JoinChannelAsync(channelId);
                }
                catch (Exception ex)
                {
                    Log($"rejoin channel {channelId} failed: {ex.Message}");
                }
            }
            if (!IsConnected || !InAnyRoom || generation != Interlocked.Read(ref _identityGeneration)) return;
            if (!_isMuted && _audioMode != AudioMode.Mute)
            {
                _capture.StartCapture();
                _isTalking = _audioMode == AudioMode.OpenMic || _ptt.IsPressed || _noteButtonDown;
            }
            _playback.StartPlayback();
            BroadcastAudioState();
        }

        /// <summary>The online server of the session when the frames carry none (Assetto Corsa's race.ini), or null.</summary>
        public string? OnlineLobby
        {
            get => _raceDetection.OnlineLobby;
            set => _raceDetection.OnlineLobby = value;
        }

        /// <summary>Feed telemetry data for race detection</summary>
        public void UpdateTelemetry(TelemetryData? data)
        {
            _raceDetection.UpdateParticipants(data);
        }

        public void SetAudioMode(AudioMode mode)
        {
            if (mode != _audioMode) Log($"audio mode {mode}");
            _audioMode = mode;

            if (mode == AudioMode.Mute)
            {
                _capture.StopCapture();
                _isMuted = true;
                _isTalking = false;
            }
            else if (InAnyRoom && IsConnected)
            {
                _capture.StartCapture();
                _isMuted = false;

                if (mode == AudioMode.OpenMic)
                {
                    _isTalking = true;
                    SetTalking(true);
                }
                else if (mode == AudioMode.PushToTalk)
                {
                    // In PTT mode, only talk when key is pressed
                    _isTalking = _ptt.IsPressed || _noteButtonDown;
                }
            }

            BroadcastAudioState();
            OnAudioModeChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// The voice-note button set to talk in the voice chat (Sound tab, "Chat"; 30 October 2026): it talks like the
        /// push-to-talk button, both may be held at once.
        /// </summary>
        public void NoteButtonTalk(bool pressed)
        {
            _noteButtonDown = pressed;
            PushToTalk(pressed, _ptt.IsPressed);
        }
        private volatile bool _noteButtonDown;

        /// <summary>A talk button went down or up; <paramref name="otherHeld"/>: the other one is still held.</summary>
        private void PushToTalk(bool pressed, bool otherHeld)
        {
            // The button is for something else now (the coaches, a note), or the room it talks to is not joined
            if (TalkChannelId == null) { if (!pressed && _isTalking && _audioMode == AudioMode.PushToTalk) SetTalking(false); return; }
            if (pressed && (_isMuted || _audioMode == AudioMode.Mute))
            {
                // 9 Oct 2026: muted by the button next to the channel, the driver talked a whole race into nothing.
                Log("push-to-talk while muted: nothing is sent");
                OnPttWhileMuted?.Invoke(this, EventArgs.Empty);
                return;
            }
            if (_audioMode == AudioMode.PushToTalk)
            {
                SetTalking(pressed || otherHeld);
            }
        }

        public void SetMuted(bool muted)
        {
            if (muted != _isMuted) Log(muted ? "muted" : "unmuted");
            _isMuted = muted;
            if (muted)
            {
                _capture.StopCapture();
                _isTalking = false;
            }
            else if (InAnyRoom && IsConnected)
            {
                _capture.StartCapture();
                // Restore talking state based on audio mode
                if (_audioMode == AudioMode.OpenMic)
                    _isTalking = true;
                else if (_audioMode == AudioMode.PushToTalk)
                    _isTalking = _ptt.IsPressed || _noteButtonDown;
            }
            BroadcastAudioState();
            OnAudioModeChanged?.Invoke(this, EventArgs.Empty);
        }

        // --- Private handlers ---

        private void SetTalking(bool talking)
        {
            if (!IsConnected || !InAnyRoom || _isMuted || _audioMode == AudioMode.Mute) return;
            _isTalking = talking;
            BroadcastAudioState(talking);
        }

        private void BroadcastAudioState(bool? isTalking = null)
        {
            if (!IsConnected) return;
            bool talking = isTalking ?? (_audioMode == AudioMode.OpenMic && !_isMuted);
            // Talking only in the room the microphone goes to; the other room sees us quiet
            int? sendTo = SendChannelId;
            foreach (var channel in new[] { _roomChannelId, _teamChannelId }.Where(c => c.HasValue).Select(c => c!.Value).Distinct())
                _ = _signaling.SendAudioStateAsync(
                    channel,
                    talking && channel == sendTo,
                    _isMuted,
                    _audioMode.ToString().ToLower());
        }

        private async Task HandleUserJoinedAsync(UserJoinedEventArgs e)
        {
            if (!IdentityCurrent || (_roomChannelId != e.ChannelId && _teamChannelId != e.ChannelId)) return;
            var generation = Interlocked.Read(ref _identityGeneration);
            if (_apiClient == null) return;
            var myUserId = _apiClient.UserId;

            // When we receive our own join event, process existing participants from server
            if (e.UserId == myUserId)
            {
                try
                {
                    if (e.Participants.ValueKind == System.Text.Json.JsonValueKind.Array)
                    {
                        Log($"in channel {e.ChannelId}: {e.Participants.GetArrayLength() - 1} other(s)");
                        foreach (var p in e.Participants.EnumerateArray())
                        {
                            if (!IsConnected || generation != Interlocked.Read(ref _identityGeneration)) return;
                            int pUserId = p.TryGetProperty("user_id", out var uid) ? uid.GetInt32() : 0;
                            string pUsername = p.TryGetProperty("username", out var un) ? un.GetString() ?? "" : "";
                            if (pUserId == 0 || pUserId == myUserId) continue;

                            // Track as known participant; a player we already talk to in the other room keeps that connection
                            bool peered;
                            lock (_peers)
                            {
                                Members(e.ChannelId)[pUserId] = pUsername;
                                peered = _peers.ContainsKey(pUserId);
                            }

                            // Initiate peer connection with existing participant
                            if (myUserId > pUserId && !peered)
                            {
                                await CreatePeerAndOffer(pUserId, pUsername);
                                if (!IsConnected || generation != Interlocked.Read(ref _identityGeneration)) return;
                            }

                            OnPeerConnected?.Invoke(this, new VoicePeerInfo
                            {
                                UserId = pUserId,
                                Username = pUsername,
                                IsConnected = false
                            });
                        }
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[Voice] Error processing participants: {ex.Message}");
                }
                return;
            }

            // Another user joined — track and create peer connection
            Log($"{e.Username} ({e.UserId}) joined channel {e.ChannelId}");
            bool known;
            lock (_peers)
            {
                Members(e.ChannelId)[e.UserId] = e.Username;
                // In the other room with us already, connected: the same connection carries this room too
                known = _peers.TryGetValue(e.UserId, out var existing) && existing.ConnectionState == RTCPeerConnectionState.connected;
            }

            if (myUserId > e.UserId && !known)
            {
                await CreatePeerAndOffer(e.UserId, e.Username);
            }

            OnPeerConnected?.Invoke(this, new VoicePeerInfo
            {
                UserId = e.UserId,
                Username = e.Username,
                IsConnected = false
            });
        }

        /// <summary>Under the _peers lock: who is in this room with us.</summary>
        private Dictionary<int, string> Members(int channelId)
        {
            if (!_members.TryGetValue(channelId, out var members)) _members[channelId] = members = new Dictionary<int, string>();
            return members;
        }

        private void HandleUserLeft(UserLeftEventArgs e)
        {
            Log($"user {e.UserId} left channel {e.ChannelId}");
            WebRtcPeerService? peerToDispose = null;
            lock (_peers)
            {
                if (_members.TryGetValue(e.ChannelId, out var members)) members.Remove(e.UserId);
                // Still in the other room with us: the connection stays
                if (_members.Values.Any(m => m.ContainsKey(e.UserId))) return;
                if (_peers.TryGetValue(e.UserId, out var peer))
                {
                    peerToDispose = peer;
                    _peers.Remove(e.UserId);
                }
            }
            // Dispose OUTSIDE lock to avoid deadlock
            try { peerToDispose?.Dispose(); } catch { }
            OnPeerDisconnected?.Invoke(this, e.UserId);
        }

        private async Task HandleOfferAsync(WebRtcOfferEventArgs e)
        {
            if (!IdentityCurrent || !InAnyRoom) return;
            var generation = Interlocked.Read(ref _identityGeneration);
            try
            {
                var peer = new WebRtcPeerService(e.FromUserId, e.FromUsername);
                WirePeerEvents(peer);

                // Parse SDP from JSON
                var sdpJson = e.Sdp;
                var offer = new RTCSessionDescriptionInit
                {
                    type = RTCSdpType.offer,
                    sdp = sdpJson.GetProperty("sdp").GetString() ?? ""
                };

                Log($"offer from {e.FromUsername} ({e.FromUserId})");
                var answer = await peer.CreateAnswerAsync(offer, _iceServers);
                if (!IdentityCurrent || generation != Interlocked.Read(ref _identityGeneration)) { peer.Dispose(); return; }
                if (answer != null)
                {
                    // A new offer from someone we already had a connection with (they reconnected): the old one is dead.
                    WebRtcPeerService? old;
                    lock (_peers)
                    {
                        _peers.TryGetValue(e.FromUserId, out old);
                        _peers[e.FromUserId] = peer;
                        _heardFrom.Remove(e.FromUserId);
                    }
                    if (old != null && !ReferenceEquals(old, peer)) { try { old.Dispose(); } catch { } }

                    await _signaling.SendAnswerAsync(e.FromUserId, new
                    {
                        type = "answer",
                        sdp = answer.sdp
                    });
                }
            }
            catch (Exception ex)
            {
                Log($"answering {e.FromUserId} failed: {ex.Message}");
            }
        }

        private async Task HandleAnswerAsync(WebRtcAnswerEventArgs e)
        {
            lock (_peers)
            {
                if (_peers.TryGetValue(e.FromUserId, out var peer))
                {
                    var sdpJson = e.Sdp;
                    var answer = new RTCSessionDescriptionInit
                    {
                        type = RTCSdpType.answer,
                        sdp = sdpJson.GetProperty("sdp").GetString() ?? ""
                    };
                    _ = peer.SetRemoteAnswerAsync(answer);
                    Log($"answer from {e.FromUserId}");
                }
            }
        }

        private void HandleIceCandidate(IceCandidateEventArgs e)
        {
            lock (_peers)
            {
                if (_peers.TryGetValue(e.FromUserId, out var peer))
                {
                    try
                    {
                        var candJson = e.Candidate;
                        var candidate = new RTCIceCandidateInit
                        {
                            candidate = candJson.GetProperty("candidate").GetString() ?? "",
                            sdpMid = candJson.TryGetProperty("sdpMid", out var mid) ? mid.GetString() : null,
                            sdpMLineIndex = candJson.TryGetProperty("sdpMLineIndex", out var idx) ?
                                idx.GetUInt16() : (ushort)0
                        };
                        peer.AddIceCandidate(candidate);
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"VoiceChat: ICE candidate error: {ex.Message}");
                    }
                }
            }
        }

        private async Task CreatePeerAndOffer(int userId, string username)
        {
            if (!IdentityCurrent || !InAnyRoom) return;
            var generation = Interlocked.Read(ref _identityGeneration);
            try
            {
                var peer = new WebRtcPeerService(userId, username);
                WirePeerEvents(peer);

                var offer = await peer.CreateOfferAsync(_iceServers);
                if (!IdentityCurrent || generation != Interlocked.Read(ref _identityGeneration)) { peer.Dispose(); return; }
                if (offer != null)
                {
                    Log($"offer to {username} ({userId})");
                    lock (_peers) { _peers[userId] = peer; }

                    await _signaling.SendOfferAsync(userId, new
                    {
                        type = "offer",
                        sdp = offer.sdp
                    });
                }
            }
            catch (Exception ex)
            {
                Log($"offer to {userId} failed: {ex.Message}");
            }
        }

        private void WirePeerEvents(WebRtcPeerService peer)
        {
            var generation = Interlocked.Read(ref _identityGeneration);
            peer.OnIceCandidateGathered += async (s, candidate) =>
            {
                if (!IdentityCurrent || generation != Interlocked.Read(ref _identityGeneration)) return;
                await _signaling.SendIceCandidateAsync(peer.RemoteUserId, new
                {
                    candidate = candidate.candidate,
                    sdpMid = candidate.sdpMid,
                    sdpMLineIndex = candidate.sdpMLineIndex
                });
            };

            peer.OnConnectionStateChanged += (s, state) =>
            {
                if (!IdentityCurrent || generation != Interlocked.Read(ref _identityGeneration)) return;
                Log($"{peer.RemoteUsername} ({peer.RemoteUserId}): {state}");
                if (state == RTCPeerConnectionState.connected)
                {
                    OnPeerConnected?.Invoke(this, new VoicePeerInfo
                    {
                        UserId = peer.RemoteUserId,
                        Username = peer.RemoteUsername,
                        IsConnected = true
                    });
                }
                else if (state == RTCPeerConnectionState.disconnected ||
                         state == RTCPeerConnectionState.failed ||
                         state == RTCPeerConnectionState.closed)
                {
                    OnPeerDisconnected?.Invoke(this, peer.RemoteUserId);
                }
            };

            peer.OnAudioReceived += (s, audioData) =>
            {
                if (!IdentityCurrent || generation != Interlocked.Read(ref _identityGeneration)) return;
                bool first;
                bool muted;
                lock (_peers)
                {
                    first = _heardFrom.Add(peer.RemoteUserId);
                    muted = _mutedPeers.Contains(peer.RemoteUserId);
                }
                if (first) Log($"first audio from {peer.RemoteUsername} ({peer.RemoteUserId}){(muted ? ", muted here" : "")}");
                if (muted) return;   // muted by this driver: not played
                // Route received Opus audio to playback service for decoding + output
                _playback.PlayOpusAudio(audioData);
            };
        }

        public void Dispose()
        {
            _capture.Dispose();
            _playback.Dispose();
            _ptt.Dispose();
            _raceDetection.Dispose();

            // Copy peers, clear inside lock, dispose outside
            List<WebRtcPeerService> peersToDispose;
            lock (_peers)
            {
                peersToDispose = new List<WebRtcPeerService>(_peers.Values);
                _peers.Clear();
                _members.Clear();
            }
            foreach (var peer in peersToDispose)
            {
                try { peer.Dispose(); } catch { }
            }

            // Dispose signaling LAST (fire-and-forget disconnect, won't block)
            _signaling.Dispose();
        }
    }
}
