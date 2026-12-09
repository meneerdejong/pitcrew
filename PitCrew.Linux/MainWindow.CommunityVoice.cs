using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private Action<bool>? _communityVoiceSetVisible;
    private Action? _communityVoiceRefresh;
    private Action<int, string>? _communityVoiceJoinTeam;
    private sealed record CommunityVoiceRoom(int Id, string Name, bool Locked, bool Unlocked, bool Race, int Participants);
    private static CommunityVoiceRoom[] CommunityVoiceRooms(JsonElement? response)
    {
        if (response is not { ValueKind: JsonValueKind.Object } data || !data.TryGetProperty("channels", out var rows) || rows.ValueKind != JsonValueKind.Array) return [];
        bool Flag(JsonElement row, string key) => row.TryGetProperty(key, out var value) && (value.ValueKind == JsonValueKind.True
            || value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n != 0);
        string Text(JsonElement row, string key) => row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
        int Number(JsonElement row, string key) => row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n : 0;
        return rows.EnumerateArray().Where(row => row.ValueKind == JsonValueKind.Object).Select(row =>
        {
            var locked = Flag(row, "has_password");
            return new CommunityVoiceRoom(Number(row, "id"), Text(row, "name"), locked, !locked || Flag(row, "unlocked"), Text(row, "channel_type") == "race", Number(row, "participant_count"));
        }).Where(room => room.Id > 0).ToArray();
    }
    private static async Task<bool> CommunityVoiceJoinSafely(Func<bool> current, Func<Task> connect, Func<bool> connected, Func<Task> join)
    {
        if (!current()) return false;
        await connect();
        if (!current() || !connected()) return false;
        await join();
        return current() && connected();
    }
    private static bool CommunityVoicePasswordValid(string password, bool required) =>
        (!required && password.Length == 0) || password.Trim().Length >= 4;
    private static string CommunityVoiceAccess(PitCrewApiClient.RoomAccess access) => access switch
    {
        PitCrewApiClient.RoomAccess.WrongPassword => L.Get("ui.voice.wrong_password"),
        PitCrewApiClient.RoomAccess.TooManyTries => L.Get("ui.voice.too_many_tries"),
        _ => L.Get("ui.voice.room_failed")
    };
    private Control CommunityVoicePage()
    {
        var source = new Views.WindowsSourceLayout(action => _translations.Add(action));
        Action? quickAction = null, teamAction = null, createAction = null, leaveAction = null, muteAction = null;
        source.Clicks["VoiceQuickSwitch_Click"] = () => quickAction?.Invoke();
        source.Clicks["VoiceTeamRoomEdit_Click"] = () => teamAction?.Invoke();
        source.Clicks["VoiceCreateChannel_Click"] = () => createAction?.Invoke();
        source.Clicks["VoiceLeaveChannel_Click"] = () => leaveAction?.Invoke();
        source.Clicks["VoiceSubMute_Click"] = () => muteAction?.Invoke();
        var page = source.Build("ChatSubContent_Voice"); page.IsVisible = true;
        T Get<T>(string name) where T : Control => (T)source.Named[name];
        var roomList = Get<StackPanel>("VoiceChannelListPanel"); var online = Get<StackPanel>("VoiceOnlineUsersPanel");
        var status = Get<TextBlock>("VoiceSubStatusText"); var disconnected = Get<Control>("VoiceNotConnectedPanel");
        var connected = Get<Control>("VoiceConnectedPanel"); var roomName = Get<TextBlock>("VoiceChannelName");
        var roomInfo = Get<TextBlock>("VoiceChannelInfo"); var peers = Get<StackPanel>("VoicePeersListPanel");
        var mode = Get<ComboBox>("VoiceSubAudioMode"); var mute = Get<Button>("VoiceSubMuteBtn");
        var volume = Get<Slider>("VoiceSubVolumeSlider"); var volumeLabel = Get<TextBlock>("VoiceSubVolumeText");
        var switchButton = Get<Button>("VoiceQuickSwitchBtn"); var edit = Get<Button>("VoiceTeamRoomEditBtn");
        var ptt = Get<Control>("VoicePttIndicator");
        bool visible = false, busy = false, updating = false; long generation = 0, bindingGeneration = 0;
        string lastTeamName = ""; CommunityVoiceRoom[] rooms = [];
        VoiceChatManager? eventVoice = null; EventHandler<JoinRefusedEventArgs>? refusedHandler = null;
        Window? roomDialog = null;
        bool Valid(CancellationToken token) => Current(token) && token == _host.ProfileToken && token == _profile && !_closing;
        void Status(string key)
        {
            status.Text = L.Get(key);
            if (key is "ui.voice.room_failed" or "ui.voice.new_channel_failed" or "ui.voice.room_locked" or "ui.voice.room_full") SetStatus(status.Text);
        }
        void RenderState()
        {
            var voice = _host.Voice; bool inRoom = voice.IsConnected && voice.CurrentChannelId.HasValue;
            disconnected.IsVisible = !inRoom; connected.IsVisible = inRoom;
            roomName.Text = (voice.InTeamRoom ? "🔒 " : "") + (voice.CurrentChannelName ?? L.Get("ui.voice.channel_name", voice.CurrentChannelId ?? 0));
            var participants = voice.ConnectedPeers; roomInfo.Text = L.Get("ui.voice.participants", participants.Count + 1);
            peers.Children.Clear();
            if (participants.Count == 0) peers.Children.Add(new TextBlock { Text = L.Get("x.nobody_else_in_this_channel"), Foreground = Brush.Parse("#50ffffff"), FontSize = 10 });
            else foreach (var peer in participants)
                peers.Children.Add(new TextBlock { Text = (peer.IsTalking ? "● " : "○ ") + peer.Username + (peer.IsMuted ? " 🔇" : ""), Foreground = Brushes.White, FontSize = 11 });
            var silent = voice.CurrentAudioMode == AudioMode.Mute || voice.IsMuted;
            mute.Content = silent ? "🔇" : "🎤"; mute.Background = Brush.Parse(silent ? "#c0e04040" : "#30ffffff");
            Avalonia.Controls.ToolTip.SetTip(mute, L.Get(silent ? "ui.voice.mic_off_tip" : "ui.voice.mic_on_tip"));
            var selectedTag = silent ? "Mute" : voice.CurrentAudioMode == AudioMode.OpenMic ? "OpenMic" : "PushToTalk";
            updating = true;
            try
            {
                mode.SelectedItem = mode.Items.OfType<Views.WindowsSourceChoice>().FirstOrDefault(x => (string?)x.Tag == selectedTag);
                volume.Value = Math.Clamp(voice.Playback.Volume * 100, volume.Minimum, volume.Maximum);
            }
            finally { updating = false; }
            volumeLabel.Text = ((int)Math.Round(volume.Value)).ToString(L.Culture) + "%";
            ptt.IsVisible = inRoom && voice.CurrentAudioMode == AudioMode.PushToTalk && voice.Ptt.IsPressed;
            switchButton.Content = L.Get(voice.InTeamRoom ? "ui.voice.switch_to_public" : lastTeamName.Length == 0 ? "ui.voice.switch_to_team" : "ui.voice.switch_to_team_named", lastTeamName);
            edit.IsVisible = true;
        }
        void AccessStatus(PitCrewApiClient.RoomAccess access)
        {
            status.Text = CommunityVoiceAccess(access); SetStatus(status.Text);
        }
        async Task Refresh(CancellationToken token)
        {
            var request = ++generation;
            if (_host.OfflineMode || !_host.Api.IsLoggedIn)
            { roomList.Children.Clear(); online.Children.Clear(); Status("ui.voice.login_first"); RenderState(); return; }
            Task<JsonElement?>? channels = null; Task<List<Dictionary<string, object>>?>? users = null;
            if (!_host.UseProfile(token, h => { channels = h.Api.GetVoiceChannelsAsync(); users = h.Api.GetOnlineUsersAsync(); })) return;
            await Task.WhenAll(channels!, users!);
            if (!Valid(token) || request != generation) return;
            var response = await channels!; var people = await users!; rooms = CommunityVoiceRooms(response);
            roomList.Children.Clear(); online.Children.Clear();
            if (response is not { ValueKind: JsonValueKind.Object }) roomList.Children.Add(new TextBlock { Text = L.Get("ui.voice.room_failed"), Foreground = Brush.Parse("#ff6b6b"), TextWrapping = TextWrapping.Wrap });
            else if (rooms.Length == 0) roomList.Children.Add(new TextBlock { Text = L.Get("ui.voice.no_channels"), Foreground = Brush.Parse("#60ffffff"), FontSize = 10 });
            foreach (var room in rooms)
            {
                var name = (room.Locked ? "🔒 " : room.Race ? "🏁 " : "🔊 ") + room.Name + " (" + room.Participants + ")";
                var button = new Button { Name = "community_voice_room_" + room.Id, Content = name, HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left, BorderThickness = new Thickness(0), Padding = new Thickness(10, 6), FontSize = 11,
                    Background = _host.Voice.CurrentChannelId == room.Id ? Brush.Parse("#304ecdc4") : Brushes.Transparent, Foreground = Brushes.White };
                button.Click += (_, _) => _ = Guarded(t => Exclusive(t, q => JoinRoom(q, room))); roomList.Children.Add(button);
            }
            if (people == null || people.Count == 0) online.Children.Add(new TextBlock { Text = L.Get("ui.chat.nobody_online"), Foreground = Brush.Parse("#60ffffff"), FontSize = 9 });
            else foreach (var person in people)
            {
                var name = person.TryGetValue("username", out var value) ? value?.ToString() ?? "" : "";
                var icon = person.TryGetValue("last_active_source", out var kind) && kind?.ToString() == "app" ? "🎮 " : "🌐 ";
                online.Children.Add(new TextBlock { Text = icon + name, Foreground = Brush.Parse("#aaffffff"), FontSize = 9 });
            }
            RenderState();
        }
        async Task<(string Name, string Password)?> PromptRoom(string title, string hint, bool askName, string initialName, bool passwordRequired)
        {
            var dialog = new Window { Title = "PitCrew", Width = 440, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Navy };
            roomDialog = dialog;
            var name = new TextBox { Text = initialName, MaxLength = 100 }; var password = new TextBox { PasswordChar = '●', MaxLength = 128 };
            var content = new StackPanel { Margin = new Thickness(18), Spacing = 8 };
            content.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap });
            content.Children.Add(new TextBlock { Text = hint, FontSize = 12, TextWrapping = TextWrapping.Wrap });
            if (askName) { content.Children.Add(Label("ui.voice.room_name")); content.Children.Add(name); }
            content.Children.Add(Label(passwordRequired ? "ui.voice.room_password" : "ui.voice.room_password_optional")); content.Children.Add(password);
            var problem = new TextBlock { Foreground = Red, TextWrapping = TextWrapping.Wrap };
            content.Children.Add(problem);
            var ok = new Button { Content = L.Get(passwordRequired ? "ui.voice.team_room_join" : "ui.voice.new_channel_create") }; var cancel = new Button { Content = L.Get("x.cancel") };
            ok.Click += (_, _) =>
            {
                if (askName && string.IsNullOrWhiteSpace(name.Text)) { problem.Text = L.Get("ui.voice.room_failed"); return; }
                if (!CommunityVoicePasswordValid(password.Text ?? "", passwordRequired)) { problem.Text = L.Get("ui.voice.password_too_short", 4); return; }
                dialog.Close(true);
            };
            cancel.Click += (_, _) => dialog.Close(false);
            content.Children.Add(Row(ok, cancel)); dialog.Content = content;
            try
            {
                var confirmed = await dialog.ShowDialog<bool>(this);
                return confirmed ? (name.Text?.Trim() ?? "", password.Text ?? "") : ((string, string)?)null;
            }
            finally { password.Text = ""; if (ReferenceEquals(roomDialog, dialog)) roomDialog = null; }
        }
        async Task<bool> Join(CancellationToken token, int id, string? name, bool team)
        {
            if (_host.OfflineMode || !_host.Api.IsLoggedIn || id <= 0) return false;
            Status("ui.voice.connecting"); VoiceChatManager? selected = null;
            {
                if (!_host.UseProfile(token, h => selected = h.Voice) || selected == null) return false;
                var voice = selected;
                bool CurrentVoice() => Valid(token) && ReferenceEquals(voice, _host.Voice);
                var success = await CommunityVoiceJoinSafely(CurrentVoice,
                    async () => { Task? pending = null; if (_host.UseProfile(token, h => { if (ReferenceEquals(voice, h.Voice)) pending = h.ConnectVoiceAsync(); }) && pending != null) await pending; },
                    () => voice.IsConnected,
                    async () => { Task? pending = null; if (_host.UseProfile(token, h => { if (ReferenceEquals(voice, h.Voice)) pending = voice.JoinChannelAsync(id, name, team); }) && pending != null) await pending; });
                if (!CurrentVoice()) return false;
                Status(success ? "ui.voice.connected" : "ui.voice.room_failed"); RenderState(); if (visible) _ = Guarded(Refresh); return success;
            }
        }
        _communityVoiceJoinTeam = (id, name) => _ = Guarded(t => Exclusive(t, q => Join(q, id, name, true)));
        async Task JoinRoom(CancellationToken token, CommunityVoiceRoom room)
        {
            if (!Valid(token)) return;
            if (room.Locked && !room.Unlocked)
            {
                var input = await PromptRoom(L.Get("ui.voice.locked_title", room.Name), L.Get("ui.voice.locked_text"), false, room.Name, true);
                if (input == null || !Valid(token)) return;
                Task<PitCrewApiClient.RoomAccess>? pending = null;
                if (!_host.UseProfile(token, h => pending = h.Api.UnlockVoiceChannelAsync(room.Id, input.Value.Password))) return;
                var access = await pending!;
                if (!Valid(token)) return;
                if (access != PitCrewApiClient.RoomAccess.Granted) { AccessStatus(access); return; }
            }
            if (await Join(token, room.Id, room.Name, room.Locked) && room.Locked) lastTeamName = room.Name;
        }
        async Task Team(CancellationToken token)
        {
            if (_host.OfflineMode || !_host.Api.IsLoggedIn) return;
            var input = await PromptRoom(L.Get("ui.voice.team_room_title"), L.Get("ui.voice.locked_text"), true, lastTeamName, true);
            if (input == null || !Valid(token) || string.IsNullOrWhiteSpace(input.Value.Name) || string.IsNullOrWhiteSpace(input.Value.Password)) return;
            Task<PitCrewApiClient.VoiceRoomResult>? pending = null;
            if (!_host.UseProfile(token, h => pending = h.Api.JoinTeamRoomAsync(input.Value.Name, input.Value.Password))) return;
            var result = await pending!;
            if (!Valid(token)) return;
            if (result.Access != PitCrewApiClient.RoomAccess.Granted || result.ChannelId is not { } id) { AccessStatus(result.Access); return; }
            if (await Join(token, id, result.Name ?? input.Value.Name, true)) lastTeamName = input.Value.Name;
        }
        async Task Quick(CancellationToken token)
        {
            if (_host.OfflineMode || !_host.Api.IsLoggedIn) return;
            if (!_host.Voice.InTeamRoom) { await Team(token); return; }
            Task<PitCrewApiClient.VoiceRoomResult>? pending = null;
            if (!_host.UseProfile(token, h => pending = h.Api.GetPublicRoomAsync())) return;
            var room = await pending!;
            if (!Valid(token)) return;
            if (room.Access != PitCrewApiClient.RoomAccess.Granted || room.ChannelId is not { } id) { Status("ui.voice.room_failed"); return; }
            await Join(token, id, room.Name, false);
        }
        async Task Create(CancellationToken token)
        {
            if (_host.OfflineMode || !_host.Api.IsLoggedIn) return;
            var input = await PromptRoom(L.Get("ui.voice.new_channel_title"), L.Get("ui.voice.new_channel_text"), true, "", false);
            if (input == null || !Valid(token) || string.IsNullOrWhiteSpace(input.Value.Name)) return;
            Task<(int? Id, string? Error)>? pending = null;
            if (!_host.UseProfile(token, h => pending = h.Api.CreateVoiceChannelAsync(input.Value.Name, string.IsNullOrEmpty(input.Value.Password) ? null : input.Value.Password))) return;
            var result = await pending!;
            if (!Valid(token)) return;
            if (result.Id is not { } id) { Status("ui.voice.new_channel_failed"); return; }
            var team = !string.IsNullOrEmpty(input.Value.Password);
            if (await Join(token, id, input.Value.Name, team) && team) lastTeamName = input.Value.Name;
        }
        async Task Leave(CancellationToken token)
        {
            if (!Valid(token)) return;
            Task? pending = null;
            if (!_host.UseProfile(token, h => pending = h.Voice.LeaveChannelAsync()) || pending == null) return;
            await pending;
            if (Valid(token)) { RenderState(); if (visible) _ = Guarded(Refresh); }
        }
        async Task Exclusive(CancellationToken token, Func<CancellationToken, Task> action)
        {
            if (busy || !Valid(token)) return;
            busy = true;
            try { await action(token); }
            finally { if (Valid(token)) busy = false; }
        }
        void BindRefused()
        {
            if (eventVoice != null && refusedHandler != null) eventVoice.OnJoinRefused -= refusedHandler;
            eventVoice = null; refusedHandler = null; var token = _profile; var revision = ++bindingGeneration;
            VoiceChatManager? voice = null; if (!_host.UseProfile(token, h => voice = h.Voice) || voice == null) return;
            eventVoice = voice;
            refusedHandler = (_, refusal) => Dispatcher.UIThread.Post(() =>
            {
                if (!Valid(token) || revision != bindingGeneration || !ReferenceEquals(voice, _host.Voice)) return;
                Status(refusal.Reason == "locked" ? "ui.voice.room_locked" : "ui.voice.room_full"); RenderState();
            });
            voice.OnJoinRefused += refusedHandler;
        }
        var lastMode = "ptt";
        mode.SelectionChanged += (_, _) =>
        {
            if (updating || !CanEdit || mode.SelectedItem is not Views.WindowsSourceChoice choice) return;
            var value = (choice.Tag as string) switch { "Mute" => "mute", "OpenMic" => "openmic", _ => "ptt" };
            if (value != "mute") { lastMode = value; _host.UseProfile(_profile, h => h.Voice.SetMuted(false)); }
            UpdatePreferences(s => s.VoiceMode = value); RenderState();
        };
        muteAction = () =>
        {
            var silent = _host.Voice.CurrentAudioMode == AudioMode.Mute || _host.Voice.IsMuted;
            if (silent) { _host.UseProfile(_profile, h => h.Voice.SetMuted(false)); UpdatePreferences(s => s.VoiceMode = lastMode); }
            else { lastMode = _host.Settings.VoiceMode is "openmic" or "open" ? "openmic" : "ptt"; UpdatePreferences(s => s.VoiceMode = "mute"); }
            RenderState();
        };
        volume.PropertyChanged += (_, e) =>
        {
            if (updating || !CanEdit || e.Property != Slider.ValueProperty) return;
            var level = (float)(volume.Value / 100d);
            _host.UseProfile(_profile, h => { h.Voice.Playback.SetVolume(level); h.Store.SaveCoachSetting("ui_output_volume", level.ToString(CultureInfo.InvariantCulture)); });
            volumeLabel.Text = ((int)Math.Round(volume.Value)).ToString(L.Culture) + "%";
        };
        quickAction = () => _ = Guarded(t => Exclusive(t, Quick)); teamAction = () => _ = Guarded(t => Exclusive(t, Team));
        createAction = () => _ = Guarded(t => Exclusive(t, Create)); leaveAction = () => _ = Guarded(t => Exclusive(t, Leave));
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        timer.Tick += (_, _) => { if (visible && !_closing) RenderState(); }; timer.Start();
        _communityVoiceSetVisible = show => { if (show == visible) return; visible = show; generation++; if (show) { RenderState(); _ = Guarded(Refresh); } };
        _communityVoiceRefresh = () => { if (visible) _ = Guarded(Refresh); };
        _translations.Add(() => { if (visible) RenderState(); });
        _profileRefresh.Add(() =>
        {
            generation++; busy = false; roomDialog?.Close(false); roomDialog = null; rooms = []; lastTeamName = ""; status.Text = ""; roomList.Children.Clear(); online.Children.Clear();
            lastMode = _host.Settings.VoiceMode is "open" or "openmic" ? "openmic" : "ptt";
            _host.UseProfile(_profile, h =>
            {
                var value = h.Store.GetCoachSetting("ui_output_volume");
                var level = float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && float.IsFinite(parsed) ? Math.Clamp(parsed, 0, 1) : 1;
                h.Voice.Playback.SetVolume(level);
            });
            BindRefused(); RenderState(); if (visible) _ = Guarded(Refresh);
        });
        Closed += (_, _) => { timer.Stop(); roomDialog?.Close(false); roomDialog = null; bindingGeneration++; if (eventVoice != null && refusedHandler != null) eventVoice.OnJoinRefused -= refusedHandler; };
        return page;
    }

    private async Task SmokeCommunityVoiceAsync(Action<string, bool> check)
    {
        using var sample = JsonDocument.Parse("{\"channels\":[{\"id\":1,\"name\":\"Lobby\",\"channel_type\":\"lobby\",\"participant_count\":2,\"has_password\":false},{\"id\":2,\"name\":\"Team\",\"has_password\":1,\"unlocked\":0}]}");
        var rooms = CommunityVoiceRooms(sample.RootElement);
        check("community_voice_room_contract", rooms.Length == 2 && !rooms[0].Locked && rooms[0].Participants == 2 && rooms[1].Locked && !rooms[1].Unlocked);
        check("community_voice_invalid_contract", CommunityVoiceRooms(null).Length == 0);
        check("community_voice_password_rules", CommunityVoicePasswordValid("", false) && !CommunityVoicePasswordValid("", true)
            && !CommunityVoicePasswordValid("123", true) && CommunityVoicePasswordValid("1234", true));
        var live = true; var connections = 0; var joins = 0;
        var success = await CommunityVoiceJoinSafely(() => live, () => { connections++; return Task.CompletedTask; }, () => true, () => { joins++; return Task.CompletedTask; });
        check("community_voice_connects_before_join", success && connections == 1 && joins == 1);
        var invalidated = await CommunityVoiceJoinSafely(() => live, () => { live = false; return Task.CompletedTask; }, () => true, () => { joins++; return Task.CompletedTask; });
        check("community_voice_stale_profile_cannot_join", !invalidated && joins == 1);
        live = true;
        var disconnected = await CommunityVoiceJoinSafely(() => live, () => Task.CompletedTask, () => false, () => { joins++; return Task.CompletedTask; });
        check("community_voice_no_join_without_signaling", !disconnected && joins == 1);
        Navigate("community");
        ((Button)FindNamed(_pages["community"], "community_voice")!).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        await Task.Delay(100);
        var page = _pages["community"];
        check("community_voice_offline_no_connection", ((Control)FindNamed(page, "VoiceNotConnectedPanel")!).IsVisible
            && ((TextBlock)FindNamed(page, "VoiceSubStatusText")!).Text == L.Get("ui.voice.login_first"));
        var originalMode = _host.Settings.VoiceMode; var originalVolume = _host.Voice.Playback.Volume;
        var mode = (ComboBox)FindNamed(page, "VoiceSubAudioMode")!; mode.SelectedIndex = 2;
        check("community_voice_mode_saves_without_hardware", _host.Settings.VoiceMode == "openmic" && _host.Voice.CurrentAudioMode == AudioMode.OpenMic);
        ((Button)FindNamed(page, "VoiceSubMuteBtn")!).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        check("community_voice_mute_updates_mode", _host.Settings.VoiceMode == "mute" && _host.Voice.CurrentAudioMode == AudioMode.Mute);
        var volume = (Slider)FindNamed(page, "VoiceSubVolumeSlider")!; volume.Value = 37;
        check("community_voice_volume_saves_for_profile", Math.Abs(_host.Voice.Playback.Volume - .37f) < .001f
            && float.TryParse(_host.Store.GetCoachSetting("ui_output_volume"), NumberStyles.Float, CultureInfo.InvariantCulture, out var saved) && Math.Abs(saved - .37f) < .001f);
        _host.UpdateSettings(s => s.VoiceMode = originalMode);
        _host.Voice.Playback.SetVolume(originalVolume); _host.Store.SaveCoachSetting("ui_output_volume", originalVolume.ToString(CultureInfo.InvariantCulture));
        Navigate("dashboard");
    }
}
