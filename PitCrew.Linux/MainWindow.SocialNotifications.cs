using System.Text.Json;
using Avalonia.Threading;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    // A binding belongs to one profile and is detached when that profile changes or the window closes.
    private void StartSocialNotifications()
    {
        VoiceChatManager? boundVoice = null;
        EventHandler<(string Kind, JsonElement Data)>? handler = null;
        CancellationToken boundProfile = default, checkedProfile = default;
        bool hasBinding = false, hasChecked = false;
        long generation = 0;

        void Detach()
        {
            generation++;
            if (boundVoice != null && handler != null) boundVoice.OnSocialPush -= handler;
            boundVoice = null; handler = null; hasBinding = false;
        }

        async Task CheckWaitingAsync(CancellationToken profile)
        {
            await RefreshSocialWaitingAsync(profile);
            try { await Task.Delay(TimeSpan.FromSeconds(20), profile); }
            catch (OperationCanceledException) { return; }
            if (!Current(profile) || profile != _profile || _host.OfflineMode || !_host.Api.IsLoggedIn) return;
            var waiting = _socialWaitingFriends + _socialWaitingTeams;
            if (waiting > 0) AppendHudMessage(L.Get("ui.social.waiting_count", waiting));
        }

        void Bind()
        {
            var profile = _profile;
            VoiceChatManager? voice = null;
            bool loggedIn = false;
            if (!_host.UseProfile(profile, h =>
            {
                voice = h.Voice; loggedIn = !h.OfflineMode && h.Api.IsLoggedIn;
            })) return;
            if (!hasBinding || profile != boundProfile || !ReferenceEquals(voice, boundVoice))
            {
                Detach();
                boundVoice = voice; boundProfile = profile; hasBinding = voice != null;
                var revision = generation;
                handler = (_, push) =>
                {
                    var data = push.Data.Clone();
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!Current(profile) || profile != _profile || revision != generation) return;
                        switch (push.Kind)
                        {
                            case "friend_changed":
                                var friends = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("status", out var status)
                                    && status.ValueKind == JsonValueKind.String && status.GetString() == "friends";
                                AppendHudMessage(L.Get(friends ? "ui.social.push_friends" : "ui.social.push_request"));
                                _socialPushRefresh?.Invoke();
                                break;
                            case "team_changed":
                                AppendHudMessage(L.Get("ui.social.push_team"));
                                _socialPushRefresh?.Invoke();
                                break;
                        }
                    });
                };
                if (voice != null) voice.OnSocialPush += handler;
            }
            if (loggedIn && (!hasChecked || checkedProfile != profile))
            {
                hasChecked = true; checkedProfile = profile;
                _ = CheckWaitingAsync(profile);
            }
            else if (!loggedIn) hasChecked = false;
        }

        _profileRefresh.Add(Bind);
        Closed += (_, _) => Detach();
    }
}
