using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// Where your voice goes (Sound tab, right column; 10 November 2026, the owner): one talk button, push-to-talk, for every
/// route. The routes are the room you are in (the race room PitCrew makes when two or more PitCrew drivers are in the same
/// race, or the lobby, or a room of a player's own), the team room, the coaches, the game's own chat and a note. Each can be
/// switched off, so the next and previous buttons (a key, or a button on the wheel or any other controller) go through only
/// the ones you use.
///
/// The voice chat sits in the race room and the team room at once (VoiceChatManager, SingleRoom off): both are heard, and the
/// button talks only to the room the route names. Until that day there were two buttons, push-to-talk for the voice chat and
/// "your talk button" for the coaches and notes, and push-to-talk could record a note too.
/// </summary>
public partial class MainWindow
{
    private enum TalkRoute { Room, Team, Coaches, GameChat, Note }

    private static readonly TalkRoute[] AllRoutes = { TalkRoute.Room, TalkRoute.Team, TalkRoute.Coaches, TalkRoute.GameChat, TalkRoute.Note };

    private TalkRoute _talkRoute = TalkRoute.Coaches;
    private readonly HashSet<TalkRoute> _routesOn = new(AllRoutes);
    private readonly PushToTalkService _routeNext = UnboundButton();
    private readonly PushToTalkService _routePrev = UnboundButton();
    private volatile bool _pressToVoiceChat;   // this press of the button talks in the voice chat (VoiceChatManager sends it)
    private bool _toldNoRoom;                   // "not in that room, kept as a note" said once per route chosen
    private bool _settingRoute;

    private static PushToTalkService UnboundButton()
    {
        var button = new PushToTalkService();
        button.SetKeyboardKey("", 0);
        return button;
    }

    private static string RouteTag(TalkRoute route) => route switch
    {
        TalkRoute.Room => "room",
        TalkRoute.Team => "team",
        TalkRoute.Coaches => "coaches",
        TalkRoute.GameChat => "game",
        _ => "note",
    };

    /// <summary>"chat" is the voice chat route of before 10 November 2026: the room you are in.</summary>
    private static TalkRoute? RouteFromTag(string? tag) => tag switch
    {
        "room" or "chat" => TalkRoute.Room,
        "team" => TalkRoute.Team,
        "coaches" => TalkRoute.Coaches,
        "game" => TalkRoute.GameChat,
        "note" => TalkRoute.Note,
        _ => null,
    };

    private RadioButton RouteChip(TalkRoute route) => route switch
    {
        TalkRoute.Room => TalkRouteRoom,
        TalkRoute.Team => TalkRouteTeam,
        TalkRoute.Coaches => TalkRouteCoaches,
        TalkRoute.GameChat => TalkRouteGame,
        _ => TalkRouteNote,
    };

    private CheckBox RouteOnBox(TalkRoute route) => route switch
    {
        TalkRoute.Room => TalkRouteOnRoom,
        TalkRoute.Team => TalkRouteOnTeam,
        TalkRoute.Coaches => TalkRouteOnCoaches,
        TalkRoute.GameChat => TalkRouteOnGame,
        _ => TalkRouteOnNote,
    };

    /// <summary>From StartVoiceNotes: the talk button and the two route buttons listen, logged in or not.</summary>
    private void StartTalkButtons()
    {
        var ptt = _voiceChatManager.Ptt;
        ptt.Initialize();
        ptt.OnPttStateChanged += (_, pressed) => TalkButton(pressed);
        ptt.StartListening();
        _voiceChatManager.SingleRoom = false;   // the race room and the team room at once
        foreach (var (button, step) in new[] { (_routeNext, 1), (_routePrev, -1) })
        {
            button.Initialize();
            button.OnPttStateChanged += (_, pressed) => { if (pressed) Dispatcher.BeginInvoke(() => StepRoute(step)); };
            button.StartListening();
        }
        foreach (var bind in new[] { BindRouteNextKeyBtn, BindRoutePrevKeyBtn, BindRouteNextJoystickBtn, BindRoutePrevJoystickBtn })
        {
            bind.ToolTip = L.Get("ui.talk_route.bind_tip");
            bind.MouseRightButtonUp += ClearRouteButton;
        }
    }

    /// <summary>
    /// The talk button went down or up, on its own thread. To a room you are in: the voice chat sends it (TalkTarget). To a
    /// room you are not in: a note, and the chat says so once. Anything else: a note, which the route reads (ListenToNote).
    /// </summary>
    private void TalkButton(bool pressed)
    {
        if (pressed)
        {
            var route = _talkRoute;
            int? room = route switch
            {
                TalkRoute.Room => _voiceChatManager.RoomChannelId,
                TalkRoute.Team => _voiceChatManager.TeamChannelId,
                _ => null,
            };
            _pressToVoiceChat = room.HasValue && _voiceChatManager.IsConnected;
            if (route is TalkRoute.Room or TalkRoute.Team && !_pressToVoiceChat && !_toldNoRoom)
            {
                _toldNoRoom = true;
                Dispatcher.BeginInvoke(() => ShowChat(L.Get(route == TalkRoute.Room ? "ui.talk_route.no_room" : "ui.talk_route.no_team_room")));
            }
        }
        if (_pressToVoiceChat)
        {
            if (!pressed) _pressToVoiceChat = false;
            return;
        }
        _voiceNotes.SetPressed(pressed);
    }

    /// <summary>The next (+1) or previous (-1) route that is on, said in the chat and by a coach.</summary>
    private void StepRoute(int step)
    {
        int at = Array.IndexOf(AllRoutes, _talkRoute);
        for (int i = 1; i <= AllRoutes.Length; i++)
        {
            var route = AllRoutes[((at + step * i) % AllRoutes.Length + AllRoutes.Length) % AllRoutes.Length];
            if (!_routesOn.Contains(route)) continue;
            if (route == _talkRoute) return;
            SetRoute(route);
            LogAction("TalkRoute", $"{RouteTag(route)} ({(step > 0 ? "next" : "previous")} button)");
            ShowChat(L.Get("ui.talk_route.now", L.Get("ui.talk_route." + RouteTag(route))));
            string coach = _coachingEngine.AnswererFor("Carlo", "");
            if (coach.Length > 0) _coachingEngine.SayAnswer(L.Get("ui.talk_route.spoken_" + RouteTag(route)), coach);
            return;
        }
    }

    private void SetRoute(TalkRoute route)
    {
        _talkRoute = route;
        _toldNoRoom = false;
        _settingRoute = true;
        try { RouteChip(route).IsChecked = true; } finally { _settingRoute = false; }
        SaveUiSetting("talk_route", RouteTag(route));
        ApplyTalkTarget();
        ShowTalkRouteHint();
    }

    /// <summary>The voice chat talks only on its own routes.</summary>
    private void ApplyTalkTarget() => _voiceChatManager.TalkTarget = _talkRoute switch
    {
        TalkRoute.Room => VoiceTalkTarget.Room,
        TalkRoute.Team => VoiceTalkTarget.Team,
        _ => VoiceTalkTarget.None,
    };

    private void TalkRoute_Changed(object sender, RoutedEventArgs e)
    {
        if (_isRestoringSettings || _settingRoute || sender is not RadioButton { IsChecked: true, Tag: string tag }) return;
        if (_coachingEngine == null || RouteFromTag(tag) is not { } route) return;   // during InitializeComponent
        SetRoute(route);
        LogAction("TalkRoute", tag);
    }

    /// <summary>A route on or off for the next and previous buttons; one stays on.</summary>
    private void TalkRouteOn_Changed(object sender, RoutedEventArgs e)
    {
        if (_isRestoringSettings || _coachingEngine == null || sender is not CheckBox { Tag: string tag } box
            || RouteFromTag(tag) is not { } route) return;
        if (box.IsChecked == true) _routesOn.Add(route);
        else if (_routesOn.Count > 1) _routesOn.Remove(route);
        else { box.IsChecked = true; return; }
        ShowRoutesOn();
        SaveUiSetting("talk_routes_off", string.Join(",", AllRoutes.Where(r => !_routesOn.Contains(r)).Select(RouteTag)));
        LogAction("TalkRoutes", string.Join(",", _routesOn.Select(RouteTag)));
    }

    private void ShowRoutesOn()
    {
        foreach (var route in AllRoutes) RouteChip(route).Opacity = _routesOn.Contains(route) ? 1 : 0.45;
    }

    /// <summary>
    /// The route, the routes that are on and the two route buttons from the profile's settings. Before 30 October there was a
    /// switch for talking back: off is "only a note".
    /// </summary>
    private void RestoreTalkBackSettings()
    {
        _talkRoute = RouteFromTag(_localStore.GetCoachSetting("ui_talk_route"))
            ?? (_localStore.GetCoachSetting("ui_talkback") == "false" ? TalkRoute.Note : TalkRoute.Coaches);
        var off = (_localStore.GetCoachSetting("ui_talk_routes_off") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(RouteFromTag).Where(r => r.HasValue).Select(r => r!.Value).ToHashSet();
        _routesOn.Clear();
        foreach (var route in AllRoutes) if (!off.Contains(route)) _routesOn.Add(route);
        if (_routesOn.Count == 0) _routesOn.Add(_talkRoute);
        foreach (var route in AllRoutes) RouteOnBox(route).IsChecked = _routesOn.Contains(route);
        RouteChip(_talkRoute).IsChecked = true;
        ShowRoutesOn();
        ApplyTalkTarget();
        RestoreRouteButton(_routeNext, "next", RouteNextKeyText, RouteNextJoystickText);
        RestoreRouteButton(_routePrev, "previous", RoutePrevKeyText, RoutePrevJoystickText);
        RestoreGameChatKey();
        ShowTalkRouteHint();
        ShowTalkBackStatus();
    }

    private void ShowTalkRouteHint()
    {
        if (TalkRouteHint == null) return;
        TalkRouteHint.Text = L.Get(_talkRoute switch
        {
            TalkRoute.Room => "ui.talk_route.room_hint",
            TalkRoute.Team => "ui.talk_route.team_hint",
            TalkRoute.Note => "x.voice_notes_hint",
            TalkRoute.GameChat => "ui.talk_route.game_hint",
            _ => "x.talkback_hint",
        });
        // The speech model is only needed when the coaches listen, or for typing in the game's chat
        TalkBackModelPanel.Visibility = _talkRoute is TalkRoute.Coaches or TalkRoute.GameChat || _wakeWordOn ? Visibility.Visible : Visibility.Collapsed;
        ShowGameChatKey();
    }

    // ── The next and previous buttons ──

    private (PushToTalkService Button, TextBlock Key, TextBlock Joystick, Button BindKey, Button BindJoystick) RouteButton(string which) =>
        which == "next"
            ? (_routeNext, RouteNextKeyText, RouteNextJoystickText, BindRouteNextKeyBtn, BindRouteNextJoystickBtn)
            : (_routePrev, RoutePrevKeyText, RoutePrevJoystickText, BindRoutePrevKeyBtn, BindRoutePrevJoystickBtn);

    private void RestoreRouteButton(PushToTalkService button, string which, TextBlock keyText, TextBlock joystickText)
    {
        var key = _localStore.GetCoachSetting($"ui_route_{which}_key");
        if (!string.IsNullOrEmpty(key))
        {
            button.SetKeyboardKeyByName(key);
            keyText.Text = key;
        }
        if (int.TryParse(_localStore.GetCoachSetting($"ui_route_{which}_joystick_button"), out int index) && index >= 0)
        {
            Guid.TryParse(_localStore.GetCoachSetting($"ui_route_{which}_joystick_device"), out var device);
            var name = _localStore.GetCoachSetting($"ui_route_{which}_joystick_device_name");
            button.SetJoystickButton(index, device, name);
            joystickText.Text = L.Get("ui.ptt.button", index + 1);
            joystickText.ToolTip = string.IsNullOrEmpty(name) ? null : name;
        }
    }

    private void BindRouteKey_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string which }) return;
        var (button, keyText, _, bindKey, _) = RouteButton(which);
        button.Initialize();
        keyText.Text = L.Get("ui.ptt.press_key");
        bindKey.IsEnabled = false;
        button.StartKeyCapture((keyName, vkCode) => Dispatcher.Invoke(() =>
        {
            bindKey.IsEnabled = true;
            button.SetKeyboardKey(keyName, vkCode);
            keyText.Text = keyName;
            SaveUiSetting($"route_{which}_key", keyName);
            LogAction("RouteButton", $"{which}: key {keyName}");
        }));
    }

    private void BindRouteJoystick_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string which }) return;
        var (button, _, joystickText, _, bindJoystick) = RouteButton(which);
        button.Initialize();
        if (button.GetJoystickDevices().Count == 0)
        {
            ShowChat(L.Get("ui.ptt.no_joystick"));
            return;
        }
        var before = joystickText.Text;
        joystickText.Text = L.Get("ui.ptt.press_button");
        bindJoystick.IsEnabled = false;
        button.StartJoystickCapture((index, device, deviceName) => Dispatcher.Invoke(() =>
        {
            bindJoystick.IsEnabled = true;
            if (index < 0)
            {
                joystickText.Text = before;
                ShowChat(L.Get("ui.ptt.no_button_pressed"));
                return;
            }
            button.SetJoystickButton(index, device, deviceName);
            joystickText.Text = L.Get("ui.ptt.button", index + 1);
            joystickText.ToolTip = deviceName;
            SaveUiSetting($"route_{which}_joystick_button", index.ToString());
            SaveUiSetting($"route_{which}_joystick_device", device.ToString());
            SaveUiSetting($"route_{which}_joystick_device_name", deviceName);
            LogAction("RouteButton", $"{which}: button {index} on {deviceName} ({device})");
        }));
    }

    /// <summary>A right-click on Bind takes that key or controller button off again.</summary>
    private void ClearRouteButton(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Button { Tag: string which } bind) return;
        e.Handled = true;
        var (button, keyText, joystickText, bindKey, _) = RouteButton(which);
        if (ReferenceEquals(bind, bindKey))
        {
            button.SetKeyboardKey("", 0);
            keyText.Text = "—";
            SaveUiSetting($"route_{which}_key", "");
        }
        else
        {
            button.SetJoystickButton(null);
            joystickText.Text = "—";
            joystickText.ToolTip = L.Get("x.not_set");
            SaveUiSetting($"route_{which}_joystick_button", "");
        }
        LogAction("RouteButton", $"{which}: {(ReferenceEquals(bind, bindKey) ? "key" : "controller button")} cleared");
    }

    /// <summary>
    /// Once: the old talk button's key and wheel button become push-to-talk's where push-to-talk had none (10 November 2026,
    /// the talk button and push-to-talk became one).
    /// </summary>
    private void MergeNoteButtonIntoPtt()
    {
        if (_localStore.GetCoachSetting("ui_talk_button_merged") == "true") return;
        SaveUiSetting("talk_button_merged", "true");
        var noteKey = _localStore.GetCoachSetting("ui_voicenote_key");
        if (!string.IsNullOrEmpty(noteKey) && string.IsNullOrEmpty(_localStore.GetCoachSetting("ui_ptt_keyboard_key")))
        {
            SaveUiSetting("ptt_keyboard_key", noteKey);
            _voiceChatManager.Ptt.SetKeyboardKeyByName(noteKey);
            PttKeyText.Text = noteKey;
            LogAction("TalkButton", $"push-to-talk takes the talk button's key {noteKey}");
        }
        var noteJoystick = _localStore.GetCoachSetting("ui_voicenote_joystick_button");
        if (!string.IsNullOrEmpty(noteJoystick) && string.IsNullOrEmpty(_localStore.GetCoachSetting("ui_ptt_joystick_button")))
        {
            SaveUiSetting("ptt_joystick_button", noteJoystick);
            SaveUiSetting("ptt_joystick_device", _localStore.GetCoachSetting("ui_voicenote_joystick_device") ?? "");
            SaveUiSetting("ptt_joystick_device_name", _localStore.GetCoachSetting("ui_voicenote_joystick_device_name") ?? "");
            RestorePttJoystick();
            LogAction("TalkButton", $"push-to-talk takes the talk button's wheel button {noteJoystick}");
        }
    }
}
