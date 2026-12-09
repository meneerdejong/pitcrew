using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private VoiceChatManager? _boundVoice;
    private readonly TextBlock _voiceState = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _voicePeers = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _channelName = InputBox();
    private readonly ListBox _channels = new() { MinHeight = 180, MaxHeight = 300 };
    private IReadOnlyList<(int Id, string Name, int Participants)> _channelData = [];
    private DispatcherTimer? _voiceTimer;
    private Control VoicePage()
    {
        var refresh = AsyncButton("x.refresh", LoadChannelsAsync); refresh.Name = "voice_channels_refresh";
        var join = AsyncButton("x.connect", async token =>
        {
            if (!_host.Api.IsLoggedIn) { SetStatus(L.Get("ui.voice.login_first")); return; }
            if (_channels.SelectedIndex < 0 || _channels.SelectedIndex >= _channelData.Count) return;
            var id = _channelData[_channels.SelectedIndex].Id; VoiceChatManager? voice = null; Task? connect = null;
            SetStatus(L.Get("ui.voice.connecting"));
            if (!_host.UseProfile(token, h => { voice = h.Voice; connect = h.ConnectVoiceAsync(); })) return;
            await connect!;
            Task? joining = null;
            if (_host.UseProfile(token, h => { if (ReferenceEquals(voice, h.Voice)) joining = voice!.JoinChannelAsync(id); }) && joining != null) await joining;
            if (Current(token)) RefreshVoiceState();
        }); join.Name = "voice_join";
        var leave = AsyncButton("x.leave", async token => { Task? leaving = null; if (!_host.UseProfile(token, h => leaving = h.Voice.LeaveChannelAsync())) return; await leaving!; if (Current(token)) RefreshVoiceState(); });
        var mute = Button("x.mute", () => { _host.UseProfile(_profile, h => h.Voice.SetMuted(!h.Voice.IsMuted)); RefreshVoiceState(); });
        var create = AsyncButton("ui.voice.new_channel_create", async token =>
        {
            if (!_host.Api.IsLoggedIn) { SetStatus(L.Get("ui.voice.login_first")); return; }
            Task<(int? Id, string? Error)>? creating = null; var name = _channelName.Text?.Trim() ?? "";
            if (!_host.UseProfile(token, h => creating = h.Api.CreateVoiceChannelAsync(name))) return;
            var result = await creating!;
            if (!Current(token)) return;
            if (result.Id is { } id) { _channelName.Text = ""; await LoadChannelsAsync(token); }
            else SetStatus(L.Get("ui.voice.error", result.Error ?? ""));
        });
        _profileRefresh.Add(() => { _channelName.Text = ""; _channelData = []; _channels.ItemsSource = null; _voicePeers.Text = ""; });
        return Scroll(Stack(Section("x.voice_channels", _voiceState, Row(refresh, join, leave, mute), _channels, _voicePeers),
            Section("ui.voice.new_channel_title", Label("ui.voice.channel_name"), _channelName, create)));
    }
    private async Task LoadChannelsAsync(CancellationToken token)
    {
        if (!_host.Api.IsLoggedIn) { SetStatus(L.Get("ui.voice.login_first")); return; }
        Task<System.Text.Json.JsonElement?>? loading = null;
        if (!_host.UseProfile(token, h => loading = h.Api.GetVoiceChannelsAsync())) return;
        var channels = await loading!;
        if (!Current(token)) return;
        var data = new List<(int, string, int)>();
        if (channels is { } json && json.TryGetProperty("channels", out var array) && array.ValueKind == System.Text.Json.JsonValueKind.Array)
            foreach (var channel in array.EnumerateArray())
            {
                if (!channel.TryGetProperty("id", out var id) || !id.TryGetInt32(out var value) || value <= 0) continue;
                var name = channel.TryGetProperty("name", out var n) && n.ValueKind == System.Text.Json.JsonValueKind.String ? n.GetString() ?? "" : "";
                var count = channel.TryGetProperty("participant_count", out var p) && p.TryGetInt32(out var number) ? number : 0;
                data.Add((value, name, count));
            }
        _channelData = data;
        _channels.ItemsSource = data.Select(c => c.Item2 + "  ·  " + c.Item3.ToString(L.Culture)).ToArray();
        if (data.Count == 0) SetStatus(L.Get("ui.voice.no_channels"));
    }
    private void BindVoice()
    {
        if (ReferenceEquals(_boundVoice, _host.Voice)) return;
        UnbindVoice(); _boundVoice = _host.Voice;
        _boundVoice.OnMicLevelChanged += MicLevelChanged;
        _voiceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _voiceTimer.Tick += VoiceTick; _voiceTimer.Start();
    }
    private void UnbindVoice()
    {
        if (_boundVoice != null) { _boundVoice.OnMicLevelChanged -= MicLevelChanged; _boundVoice.Ptt.StopCapture(); _boundVoice.Capture.StopTest(); _boundVoice.Playback.StopTest(); }
        if (_voiceTimer != null) { _voiceTimer.Stop(); _voiceTimer.Tick -= VoiceTick; _voiceTimer = null; }
        _boundVoice = null;
    }
    private void MicLevelChanged(object? sender, float level)
    {
        var identity = sender;
        Dispatcher.UIThread.Post(() => { if (!_closing && ReferenceEquals(identity, _host.Voice)) _micLevel.Value = level; });
    }
    private void VoiceTick(object? sender, EventArgs e) { if (!_closing && _route == "voice") RefreshVoiceState(); if (!_closing && _route == "sound") RefreshRadioStatus(); }
    private void RefreshVoiceState()
    {
        var voice = _host.Voice;
        _voiceState.Text = L.Get("x.server_connection") + ": " + (voice.IsConnected ? "✓" : "—")
            + (voice.CurrentChannelId.HasValue ? "  ·  " + L.Get("x.channel") + " " + voice.CurrentChannelId : "")
            + (voice.IsMuted ? "  ·  " + L.Get("x.mute") : "");
        _voicePeers.Text = string.Join("\n", voice.ConnectedPeers.Select(p => (p.IsTalking ? "● " : "○ ") + p.Username + (p.IsMuted ? "  " + L.Get("x.mute") : "")));
    }
}
