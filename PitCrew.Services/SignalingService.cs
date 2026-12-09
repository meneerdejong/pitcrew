using System;
using System.Text.Json;
using System.Threading.Tasks;
using SocketIOClient;

namespace PitCrewSharp.Services
{
    // Event args classes
    public class WebRtcOfferEventArgs : EventArgs
    {
        public int FromUserId { get; set; }
        public string FromUsername { get; set; } = "";
        public JsonElement Sdp { get; set; }
    }

    public class WebRtcAnswerEventArgs : EventArgs
    {
        public int FromUserId { get; set; }
        public JsonElement Sdp { get; set; }
    }

    public class IceCandidateEventArgs : EventArgs
    {
        public int FromUserId { get; set; }
        public JsonElement Candidate { get; set; }
    }

    public class UserJoinedEventArgs : EventArgs
    {
        public int UserId { get; set; }
        public string Username { get; set; } = "";
        public int ChannelId { get; set; }
        public JsonElement Participants { get; set; }
    }

    public class UserLeftEventArgs : EventArgs
    {
        public int UserId { get; set; }
        public string Username { get; set; } = "";
        public int ChannelId { get; set; }
    }

    /// <summary>The server did not seat us: "locked" (a team room without its password given) or "full".</summary>
    public class JoinRefusedEventArgs : EventArgs
    {
        public int ChannelId { get; set; }
        public string Reason { get; set; } = "";
    }

    public class AudioStateEventArgs : EventArgs
    {
        public int UserId { get; set; }
        public bool IsTalking { get; set; }
        public bool IsMuted { get; set; }
        public string AudioMode { get; set; } = "ptt";
    }

    /// <summary>
    /// WebSocket signaling client using SocketIOClient.
    /// Connects to Flask-SocketIO server for WebRTC signaling relay.
    /// </summary>
    /// <summary>The voice server could not be reached or refused us; the message is for the user, in their language.</summary>
    public class VoiceConnectException : Exception
    {
        public VoiceConnectException(string message, Exception? inner = null) : base(message, inner) { }
    }

    public class SignalingService : IDisposable
    {
        private SocketIOClient.SocketIO? _socket;
        private bool _isConnected;
        private readonly SemaphoreSlim _connectLock = new(1, 1);

        public bool IsConnected => _isConnected;

        /// <summary>"websocket" or "polling" once connected, for the log.</summary>
        public string Transport { get; private set; } = "";

        private static void Log(string text) =>
            AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] Voice: {text}{Environment.NewLine}");

        // Events
        public event EventHandler<WebRtcOfferEventArgs>? OnOfferReceived;
        public event EventHandler<WebRtcAnswerEventArgs>? OnAnswerReceived;
        public event EventHandler<IceCandidateEventArgs>? OnIceCandidateReceived;
        public event EventHandler<UserJoinedEventArgs>? OnUserJoined;
        public event EventHandler<UserLeftEventArgs>? OnUserLeft;
        public event EventHandler<JoinRefusedEventArgs>? OnJoinRefused;
        public event EventHandler<AudioStateEventArgs>? OnAudioStateChanged;
        public event EventHandler<bool>? OnConnectionStateChanged;
        public event EventHandler? OnSessionRevoked;

        /// <summary>
        /// The socket came back by itself after a drop. The server forgets a dropped connection's channels (a new session
        /// id), so whoever was in a channel has to join it again: on 9 Oct 2026 every drop left both drivers of an AMS2 lobby
        /// alone in their own channel while the app still showed them in it.
        /// </summary>
        public event EventHandler? OnReconnected;

        /// <summary>A chat message for this user (the server's "new_message": conversation_id and message).</summary>
        public event EventHandler<JsonElement>? OnChatMessage;

        /// <summary>The player's own message, sent from a session of theirs (the server's "own_message"): it updates the chat
        /// on every session and is never announced as incoming.</summary>
        public event EventHandler<JsonElement>? OnOwnChatMessage;

        /// <summary>A player came online (true) or went offline (false): user id.</summary>
        public event EventHandler<(int UserId, bool Online)>? OnPresence;

        /// <summary>Something changed in this player's friends or teams: friend_changed, team_changed.</summary>
        public event EventHandler<(string Kind, JsonElement Data)>? OnSocialPush;

        /// <summary>
        /// The personal chat room on the server (user_{id}): only then does the server push new messages and presence to this
        /// app. It was never joined, so the app polled the conversation list every 15 seconds and rebuilt the Community tab
        /// each time (10 Oct 2026: "very annoying seeing it refresh"). A new session id after a reconnect has to join again.
        /// </summary>
        private static void JoinChat(SocketIOClient.SocketIO socket)
        {
            _ = Task.Run(async () =>
            {
                try { await socket.EmitAsync("join_chat"); }
                catch (Exception ex) { Log($"join_chat failed: {ex.Message}"); }
            });
        }

        /// <summary>
        /// Waits until the current socket is connected, at most <paramref name="timeout"/>. False at once without a socket.
        /// A socket that dropped reconnects by itself within seconds; connecting a second one alongside left two sessions of
        /// the same driver on the server, and the old one's late disconnect took the driver out of the channel again.
        /// </summary>
        public async Task<bool> WaitConnectedAsync(TimeSpan timeout)
        {
            var until = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < until)
            {
                if (_isConnected) return true;
                if (_socket == null) return false;
                await Task.Delay(250);
            }
            return _isConnected;
        }

        public async Task ConnectAsync(string serverUrl, string jwtToken)
        {
            await _connectLock.WaitAsync();
            try
            {
                // Pressing join again while a connect is running waits for it instead of starting a second socket.
                if (_isConnected)
                {
                    System.Diagnostics.Debug.WriteLine("Signaling: Already connected, skipping");
                    return;
                }

                System.Diagnostics.Debug.WriteLine($"Signaling: Connecting to '{serverUrl}' (token length: {jwtToken?.Length ?? 0})...");

                // Validate and normalize the URL
                if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out var uri))
                {
                    // Try adding trailing slash
                    if (!Uri.TryCreate(serverUrl + "/", UriKind.Absolute, out uri))
                    {
                        throw new ArgumentException($"Invalid server URL: '{serverUrl}'");
                    }
                }
                var normalizedUrl = uri.ToString().TrimEnd('/');

                // WebSocket first. A proxy that does not pass the Upgrade header on refuses it: api.pitcrewdrive.nl did in
                // September 2026, and every join failed after 11 attempts and 22 seconds (bug report BR-00001). Long-polling
                // goes through any HTTP proxy, and signaling is a handful of small messages.
                var result = await TryConnectAsync(normalizedUrl, jwtToken ?? "", SocketIOClient.Transport.TransportProtocol.WebSocket);
                if (result == ConnectResult.Failed)
                    result = await TryConnectAsync(normalizedUrl, jwtToken ?? "", SocketIOClient.Transport.TransportProtocol.Polling);
                if (result == ConnectResult.Rejected) throw new VoiceConnectException(Localization.L.Get("ui.voice.rejected"));
                if (result == ConnectResult.Failed) throw new VoiceConnectException(Localization.L.Get("ui.voice.server_unreachable"));
            }
            finally
            {
                _connectLock.Release();
            }
        }

        private enum ConnectResult { Connected, Failed, Rejected }

        private async Task<ConnectResult> TryConnectAsync(string url, string token, SocketIOClient.Transport.TransportProtocol transport)
        {
            DropSocket();
            string name = transport == SocketIOClient.Transport.TransportProtocol.WebSocket ? "websocket" : "polling";
            string? error = null;
            var socket = new SocketIOClient.SocketIO(url, new SocketIOOptions
            {
                Query = new[] { new KeyValuePair<string, string>("token", token) },
                Transport = transport,
                AutoUpgrade = false,
                // One try while finding a transport that works; reconnecting is switched on once connected.
                Reconnection = false,
                ReconnectionAttempts = 10,
                ReconnectionDelay = 2000,
                ConnectionTimeout = TimeSpan.FromSeconds(10)
            });
            _socket = socket;
            Wire(socket, e => error ??= e);

            try
            {
                await socket.ConnectAsync();
            }
            catch (Exception ex)
            {
                Log($"{url} via {name} failed: {ex.Message}");
                DropSocket();
                return ConnectResult.Failed;
            }

            // The transport works but the server said no (an expired or unknown token, a blocked account): SocketIOClient returns
            // without an exception and without a connection. The app used to carry on and show "Connected to channel!".
            if (!socket.Connected)
            {
                Log($"{url} via {name}: refused by the server ({error ?? "no reason given"})");
                DropSocket();
                return ConnectResult.Rejected;
            }

            socket.Options.Reconnection = true;
            _isConnected = true;
            Transport = name;
            Log($"connected to {url} via {name}");
            JoinChat(socket);
            return ConnectResult.Connected;
        }

        /// <summary>Forgets the current socket and closes it in the background.</summary>
        private void DropSocket()
        {
            var old = _socket;
            _socket = null;
            _isConnected = false;
            if (old == null) return;
            old.Options.Reconnection = false;
            _ = Task.Run(async () =>
            {
                try { await Task.WhenAny(old.DisconnectAsync(), Task.Delay(2000)); } catch { }
                try { old.Dispose(); } catch { }
            });
        }

        private void Wire(SocketIOClient.SocketIO socket, Action<string> onError)
        {
            // Only the current socket changes the state: a socket that was dropped can still report in while it closes.
            bool connectedBefore = false;
            socket.OnConnected += (sender, e) =>
            {
                if (!ReferenceEquals(socket, _socket)) return;
                _isConnected = true;
                OnConnectionStateChanged?.Invoke(this, true);
                if (connectedBefore)
                {
                    Log("reconnected");
                    JoinChat(socket);
                    OnReconnected?.Invoke(this, EventArgs.Empty);
                }
                connectedBefore = true;
            };

            socket.OnDisconnected += (sender, e) =>
            {
                if (!ReferenceEquals(socket, _socket)) return;
                bool was = _isConnected;
                _isConnected = false;
                if (was) Log($"disconnected ({e})");
                OnConnectionStateChanged?.Invoke(this, false);
            };

            socket.OnError += (sender, e) =>
            {
                onError(e);
                System.Diagnostics.Debug.WriteLine($"Signaling: Error: {e}");
            };

            socket.OnReconnectAttempt += (sender, attempt) =>
            {
                System.Diagnostics.Debug.WriteLine($"Signaling: Reconnect attempt {attempt}");
            };

            socket.OnReconnectFailed += (sender, e) =>
            {
                if (ReferenceEquals(socket, _socket)) Log("reconnecting failed");
            };

            socket.On("session_revoked", _ =>
            {
                if (ReferenceEquals(socket, _socket)) OnSessionRevoked?.Invoke(this, EventArgs.Empty);
            });

            // Chat: pushed by the server once the chat room is joined (JoinChat)
            socket.On("new_message", response =>
            {
                if (!ReferenceEquals(socket, _socket)) return;
                try { OnChatMessage?.Invoke(this, response.GetValue<JsonElement>()); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Signaling: new_message parse error: {ex.Message}"); }
            });
            socket.On("own_message", response =>
            {
                if (!ReferenceEquals(socket, _socket)) return;
                try { OnOwnChatMessage?.Invoke(this, response.GetValue<JsonElement>()); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Signaling: own_message parse error: {ex.Message}"); }
            });
            foreach (var kind in new[] { "friend_changed", "team_changed" })
            {
                socket.On(kind, response =>
                {
                    if (!ReferenceEquals(socket, _socket)) return;
                    try { OnSocialPush?.Invoke(this, (kind, response.GetValue<JsonElement>())); }
                    catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Signaling: {kind} parse error: {ex.Message}"); }
                });
            }
            socket.On("user_online", response =>
            {
                if (!ReferenceEquals(socket, _socket)) return;
                try { OnPresence?.Invoke(this, (response.GetValue<JsonElement>().GetProperty("user_id").GetInt32(), true)); }
                catch { }
            });
            socket.On("user_offline", response =>
            {
                if (!ReferenceEquals(socket, _socket)) return;
                try { OnPresence?.Invoke(this, (response.GetValue<JsonElement>().GetProperty("user_id").GetInt32(), false)); }
                catch { }
            });

            // Voice chat events
            socket.On("user_joined", response =>
            {
                if (!ReferenceEquals(socket, _socket)) return;
                try
                {
                    var data = response.GetValue<JsonElement>();
                    OnUserJoined?.Invoke(this, new UserJoinedEventArgs
                    {
                        UserId = data.GetProperty("user_id").GetInt32(),
                        Username = data.GetProperty("username").GetString() ?? "",
                        ChannelId = data.GetProperty("channel_id").GetInt32(),
                        Participants = data.GetProperty("participants")
                    });
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Signaling: user_joined parse error: {ex.Message}");
                }
            });

            // A join the server refused: a team room we gave no password for, or a room without a free seat. Before, the app
            // said "connected" and sat in a room of one.
            foreach (var (name, reason) in new[] { ("voice_channel_locked", "locked"), ("voice_channel_full", "full") })
            {
                socket.On(name, response =>
                {
                    if (!ReferenceEquals(socket, _socket)) return;
                    try
                    {
                        var data = response.GetValue<JsonElement>();
                        Log($"join channel {data.GetProperty("channel_id").GetInt32()} refused: {reason}");
                        OnJoinRefused?.Invoke(this, new JoinRefusedEventArgs
                        {
                            ChannelId = data.GetProperty("channel_id").GetInt32(),
                            Reason = reason,
                        });
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"Signaling: {name} parse error: {ex.Message}");
                    }
                });
            }

            socket.On("user_left", response =>
            {
                if (!ReferenceEquals(socket, _socket)) return;
                try
                {
                    var data = response.GetValue<JsonElement>();
                    OnUserLeft?.Invoke(this, new UserLeftEventArgs
                    {
                        UserId = data.GetProperty("user_id").GetInt32(),
                        Username = data.GetProperty("username").GetString() ?? "",
                        ChannelId = data.GetProperty("channel_id").GetInt32()
                    });
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Signaling: user_left parse error: {ex.Message}");
                }
            });

            socket.On("webrtc_offer", response =>
            {
                if (!ReferenceEquals(socket, _socket)) return;
                try
                {
                    var data = response.GetValue<JsonElement>();
                    OnOfferReceived?.Invoke(this, new WebRtcOfferEventArgs
                    {
                        FromUserId = data.GetProperty("from_user_id").GetInt32(),
                        FromUsername = data.GetProperty("from_username").GetString() ?? "",
                        Sdp = data.GetProperty("sdp")
                    });
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Signaling: webrtc_offer parse error: {ex.Message}");
                }
            });

            socket.On("webrtc_answer", response =>
            {
                if (!ReferenceEquals(socket, _socket)) return;
                try
                {
                    var data = response.GetValue<JsonElement>();
                    OnAnswerReceived?.Invoke(this, new WebRtcAnswerEventArgs
                    {
                        FromUserId = data.GetProperty("from_user_id").GetInt32(),
                        Sdp = data.GetProperty("sdp")
                    });
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Signaling: webrtc_answer parse error: {ex.Message}");
                }
            });

            socket.On("webrtc_ice_candidate", response =>
            {
                if (!ReferenceEquals(socket, _socket)) return;
                try
                {
                    var data = response.GetValue<JsonElement>();
                    OnIceCandidateReceived?.Invoke(this, new IceCandidateEventArgs
                    {
                        FromUserId = data.GetProperty("from_user_id").GetInt32(),
                        Candidate = data.GetProperty("candidate")
                    });
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Signaling: ice_candidate parse error: {ex.Message}");
                }
            });

            socket.On("audio_state_changed", response =>
            {
                if (!ReferenceEquals(socket, _socket)) return;
                try
                {
                    var data = response.GetValue<JsonElement>();
                    OnAudioStateChanged?.Invoke(this, new AudioStateEventArgs
                    {
                        UserId = data.GetProperty("user_id").GetInt32(),
                        IsTalking = data.GetProperty("is_talking").GetBoolean(),
                        IsMuted = data.GetProperty("is_muted").GetBoolean(),
                        AudioMode = data.GetProperty("audio_mode").GetString() ?? "ptt"
                    });
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Signaling: audio_state parse error: {ex.Message}");
                }
            });
        }

        public Task DisconnectAsync()
        {
            // Detach locally before any network wait. A later login can never reuse this socket or its events.
            bool wasConnected = _isConnected;
            DropSocket();
            if (wasConnected) OnConnectionStateChanged?.Invoke(this, false);
            return Task.CompletedTask;
        }

        public async Task JoinChannelAsync(int channelId)
        {
            System.Diagnostics.Debug.WriteLine($"Signaling: JoinChannel {channelId} (socket={_socket != null}, connected={_isConnected})");
            // Not connected is an error, not a silent return: the window said "Connected to channel!" while nothing was.
            if (_socket == null || !_isConnected)
            {
                Log($"join channel {channelId} while not connected");
                throw new VoiceConnectException(Localization.L.Get("ui.voice.not_connected"));
            }
            await _socket.EmitAsync("join_voice_channel", new { channel_id = channelId });
            System.Diagnostics.Debug.WriteLine($"Signaling: join_voice_channel emitted for channel {channelId}");
        }

        public async Task LeaveChannelAsync(int channelId)
        {
            if (_socket == null || !_isConnected) return;
            await _socket.EmitAsync("leave_voice_channel", new { channel_id = channelId });
        }

        public async Task SendOfferAsync(int targetUserId, object sdp)
        {
            if (_socket == null || !_isConnected) return;
            await _socket.EmitAsync("webrtc_offer", new { target_user_id = targetUserId, sdp });
        }

        public async Task SendAnswerAsync(int targetUserId, object sdp)
        {
            if (_socket == null || !_isConnected) return;
            await _socket.EmitAsync("webrtc_answer", new { target_user_id = targetUserId, sdp });
        }

        public async Task SendIceCandidateAsync(int targetUserId, object candidate)
        {
            if (_socket == null || !_isConnected) return;
            await _socket.EmitAsync("webrtc_ice_candidate", new { target_user_id = targetUserId, candidate });
        }

        public async Task SendAudioStateAsync(int channelId, bool isTalking, bool isMuted, string audioMode)
        {
            if (_socket == null || !_isConnected) return;
            await _socket.EmitAsync("audio_state_changed", new
            {
                channel_id = channelId,
                is_talking = isTalking,
                is_muted = isMuted,
                audio_mode = audioMode
            });
        }

        public void Dispose()
        {
            _isConnected = false;
            var socket = _socket;
            _socket = null;
            if (socket != null)
            {
                // Fire-and-forget with timeout — never block the UI thread
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var disconnectTask = socket.DisconnectAsync();
                        await Task.WhenAny(disconnectTask, Task.Delay(2000));

                        // Observe any exception from the disconnect task to prevent
                        // UnobservedTaskException crash (even if timeout won)
                        _ = disconnectTask.ContinueWith(t =>
                        {
                            if (t.IsFaulted)
                                System.Diagnostics.Debug.WriteLine($"Signaling: Disconnect exception (observed): {t.Exception?.InnerException?.Message}");
                        }, TaskContinuationOptions.OnlyOnFaulted);
                    }
                    catch { }
                    finally
                    {
                        try { socket.Dispose(); } catch { }
                    }
                });
            }
        }
    }
}
