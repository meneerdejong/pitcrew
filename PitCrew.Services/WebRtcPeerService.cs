using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Concentus.Structs;
using Concentus.Enums;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

namespace PitCrewSharp.Services
{
    /// <summary>
    /// Manages a single WebRTC peer connection using SIPSorcery.
    /// Audio-only: captures microphone PCM, encodes to Opus, sends via WebRTC, receives from remote peer.
    /// One instance per remote user in the voice channel.
    /// </summary>
    public class WebRtcPeerService : IDisposable
    {
        private RTCPeerConnection? _peerConnection;
        private OpusEncoder? _encoder;
        private readonly int _remoteUserId;
        private readonly string _remoteUsername;
        private readonly object _lifecycleGate = new();
        private readonly object _sendGate = new();
        private readonly IPAddress? _bindAddress;
        private long _generation;
        private bool _disposed;

        // Opus encoding constants (match AudioCaptureService format)
        private const int SampleRate = 48000;
        private const int Channels = 1;
        private const int FrameSizeMs = 20;
        private const int FrameSizeSamples = SampleRate * FrameSizeMs / 1000; // 960 samples per 20ms frame

        public int RemoteUserId => _remoteUserId;
        public string RemoteUsername => _remoteUsername;
        public RTCPeerConnectionState ConnectionState { get { lock (_lifecycleGate) return _peerConnection?.connectionState ?? RTCPeerConnectionState.closed; } }

        /// <summary>Fired when connection state changes</summary>
        public event EventHandler<RTCPeerConnectionState>? OnConnectionStateChanged;

        /// <summary>Fired for an authenticated remote Opus RTP payload; AudioPlaybackService decodes it.</summary>
        public event EventHandler<byte[]>? OnAudioReceived;

        /// <summary>Fired when an ICE candidate is gathered (needs to be sent via signaling)</summary>
        public event EventHandler<RTCIceCandidateInit>? OnIceCandidateGathered;

        public WebRtcPeerService(int remoteUserId, string remoteUsername) : this(remoteUserId, remoteUsername, null) { }

        /// <summary>An explicit local bind is useful on a chosen interface and for isolated loopback diagnostics.</summary>
        public WebRtcPeerService(int remoteUserId, string remoteUsername, IPAddress? bindAddress)
        {
            _remoteUserId = remoteUserId;
            _remoteUsername = remoteUsername;
            _bindAddress = bindAddress;
        }

        /// <summary>Create an SDP offer to send to the remote peer</summary>
        public async Task<RTCSessionDescriptionInit?> CreateOfferAsync(List<RTCIceServer> iceServers)
        {
            var pc = CreatePeerConnection(iceServers);
            if (pc == null) return null;
            try
            {

                // Add audio track (send)
                // RFC 7587: Opus SDP rtpmap MUST use /2 channel count even for mono
                // This produces "opus/48000/2" — actual encoding stays mono via OpusEncoder
                var audioTrack = new MediaStreamTrack(
                    new AudioFormat(AudioCodecsEnum.OPUS, 111, 48000, 2, null));
                pc.addTrack(audioTrack);

                var offer = pc.createOffer();
                await pc.setLocalDescription(offer);

                return IsCurrent(pc) ? offer : null;
            }
            catch (Exception ex) { Abandon(pc); System.Diagnostics.Debug.WriteLine($"WebRTC offer: {ex.Message}"); return null; }
        }

        /// <summary>Create an SDP answer in response to a received offer</summary>
        public async Task<RTCSessionDescriptionInit?> CreateAnswerAsync(
            RTCSessionDescriptionInit offer,
            List<RTCIceServer> iceServers)
        {
            var pc = CreatePeerConnection(iceServers);
            if (pc == null) return null;
            try
            {

                // Add audio track (send)
                // RFC 7587: Opus SDP rtpmap MUST use /2 channel count even for mono
                var audioTrack = new MediaStreamTrack(
                    new AudioFormat(AudioCodecsEnum.OPUS, 111, 48000, 2, null));
                pc.addTrack(audioTrack);

                var result = pc.setRemoteDescription(offer);
                if (result != SetDescriptionResultEnum.OK)
                {
                    System.Diagnostics.Debug.WriteLine($"WebRTC: setRemoteDescription failed: {result}");
                    Abandon(pc);
                    return null;
                }

                var answer = pc.createAnswer();
                await pc.setLocalDescription(answer);

                return IsCurrent(pc) ? answer : null;
            }
            catch (Exception ex) { Abandon(pc); System.Diagnostics.Debug.WriteLine($"WebRTC answer: {ex.Message}"); return null; }
        }

        /// <summary>Set remote SDP answer (after sending an offer)</summary>
        public Task SetRemoteAnswerAsync(RTCSessionDescriptionInit answer)
        {
            RTCPeerConnection? pc;
            lock (_lifecycleGate) pc = _disposed ? null : _peerConnection;
            if (pc == null) return Task.CompletedTask;
            try
            {
                var result = pc.setRemoteDescription(answer);
                if (result != SetDescriptionResultEnum.OK)
                {
                    System.Diagnostics.Debug.WriteLine($"WebRTC: setRemoteAnswer failed: {result}");
                }
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"WebRTC remote answer: {ex.Message}"); }
            return Task.CompletedTask;
        }

        /// <summary>Add an ICE candidate received from signaling</summary>
        public void AddIceCandidate(RTCIceCandidateInit candidate)
        {
            RTCPeerConnection? pc;
            lock (_lifecycleGate) pc = _disposed ? null : _peerConnection;
            try { pc?.addIceCandidate(candidate); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"WebRTC ICE candidate: {ex.Message}"); }
        }

        /// <summary>Send audio data to the remote peer (PCM → Opus encode → RTP)</summary>
        public void SendAudio(byte[] pcmData)
        {
            RTCPeerConnection? pc = null;
            byte[]? opusFrame = null;
            try
            {
                lock (_sendGate)
                {
                    lock (_lifecycleGate) pc = _disposed ? null : _peerConnection;
                    if (pc?.connectionState != RTCPeerConnectionState.connected) return;
                    // Initialize Opus encoder on first use
                    if (_encoder == null)
                    {
#pragma warning disable CS0618 // Concentus 2.x obsolete but functional
                        _encoder = new OpusEncoder(SampleRate, Channels, OpusApplication.OPUS_APPLICATION_VOIP);
#pragma warning restore CS0618
                        _encoder.Bitrate = 32000;       // 32kbps — good quality for voice
                        _encoder.Complexity = 5;         // Balanced CPU/quality
                        _encoder.SignalType = OpusSignal.OPUS_SIGNAL_VOICE;
                        System.Diagnostics.Debug.WriteLine("WebRTC: Opus encoder initialized (48kHz, mono, 32kbps)");
                    }

                    // Convert byte[] PCM to short[] samples
                    int sampleCount = pcmData.Length / 2;

                    // Opus only accepts specific frame sizes: 120, 240, 480, 960, 1920, 2880 samples
                    // If buffer is not exactly 960 (20ms), resample to fit
                    if (sampleCount != FrameSizeSamples)
                    {
                        // Pad short buffers, truncate long ones to exactly 960 samples
                        var padded = new byte[FrameSizeSamples * 2];
                        int copyBytes = Math.Min(pcmData.Length, padded.Length);
                        Array.Copy(pcmData, padded, copyBytes);
                        pcmData = padded;
                        sampleCount = FrameSizeSamples;
                    }

                    short[] pcmSamples = new short[sampleCount];
                    for (int i = 0; i < sampleCount; i++)
                    {
                        pcmSamples[i] = (short)(pcmData[i * 2] | (pcmData[i * 2 + 1] << 8));
                    }

                    // Encode PCM to Opus — Concentus 2.x obsolete but functional
                    byte[] opusOutput = new byte[4000]; // Max Opus frame size
#pragma warning disable CS0618
                    int encodedBytes = _encoder.Encode(pcmSamples, 0, sampleCount, opusOutput, 0, opusOutput.Length);
#pragma warning restore CS0618

                    if (encodedBytes > 0)
                    {
                        // Send only the encoded bytes (not the whole buffer)
                        opusFrame = new byte[encodedBytes];
                        Array.Copy(opusOutput, opusFrame, encodedBytes);
                    }
                }
                // Do not hold the encoder gate while transport callbacks can run.
                // Duration is in RTP clock units: 20ms at 48kHz is 960 units.
                if (opusFrame != null && pc != null && IsCurrent(pc)) pc.SendAudio((uint)FrameSizeSamples, opusFrame);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"WebRTC: SendAudio error: {ex.Message}");
            }
        }

        private RTCPeerConnection? CreatePeerConnection(List<RTCIceServer> iceServers)
        {
            RTCPeerConnection? previous;
            long generation;
            lock (_lifecycleGate)
            {
                if (_disposed) return null;
                generation = ++_generation;
                previous = _peerConnection; _peerConnection = null;
            }
            Close(previous);
            RTCPeerConnection? created = null;
            try
            {
                var config = new RTCConfiguration
                {
                    iceServers = iceServers,
                    X_BindAddress = _bindAddress
                };

                var pc = created = new RTCPeerConnection(config);
                bool accepted;
                lock (_sendGate)
                    lock (_lifecycleGate)
                    {
                        accepted = !_disposed && generation == _generation;
                        if (accepted) { _peerConnection = pc; _encoder = null; }
                    }
                if (!accepted) { Close(pc); return null; }

                pc.onconnectionstatechange += (state) =>
                {
                    if (!IsCurrent(pc)) return;
                    System.Diagnostics.Debug.WriteLine($"WebRTC [{_remoteUsername}]: {state}");
                    OnConnectionStateChanged?.Invoke(this, state);
                };

                pc.onicecandidate += (candidate) =>
                {
                    if (candidate != null && IsCurrent(pc))
                    {
                        OnIceCandidateGathered?.Invoke(this, new RTCIceCandidateInit
                        {
                            candidate = candidate.ToString(),
                            sdpMid = candidate.sdpMid,
                            sdpMLineIndex = candidate.sdpMLineIndex
                        });
                    }
                };

                // Handle received audio from remote peer
                pc.OnRtpPacketReceived += (IPEndPoint rep, SDPMediaTypesEnum mediaType, RTPPacket pkt) =>
                {
                    if (mediaType == SDPMediaTypesEnum.audio && IsCurrent(pc))
                    {
                        // SIPSorcery has authenticated/decrypted SRTP; this is still encoded Opus.
                        OnAudioReceived?.Invoke(this, pkt.Payload);
                    }
                };

                return pc;
            }
            catch (Exception ex)
            {
                if (created != null) Abandon(created);
                System.Diagnostics.Debug.WriteLine($"WebRTC: CreatePeerConnection failed: {ex.Message}");
                return null;
            }
        }

        public void Dispose()
        {
            RTCPeerConnection? pc;
            lock (_lifecycleGate)
            {
                if (_disposed) return;
                _disposed = true; _generation++;
                pc = _peerConnection; _peerConnection = null;
            }
            Close(pc);
            lock (_sendGate) _encoder = null;
        }

        private bool IsCurrent(RTCPeerConnection pc) { lock (_lifecycleGate) return !_disposed && ReferenceEquals(_peerConnection, pc); }

        private void Abandon(RTCPeerConnection pc)
        {
            lock (_lifecycleGate) if (ReferenceEquals(_peerConnection, pc)) { _peerConnection = null; _generation++; }
            Close(pc);
        }

        private static void Close(RTCPeerConnection? pc)
        {
            if (pc == null) return;
            try { pc.close(); } catch { }
            try { pc.Dispose(); } catch { }
        }
    }
}
