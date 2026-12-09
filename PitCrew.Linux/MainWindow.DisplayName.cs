using Avalonia.Controls;
using Avalonia.Input;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private readonly TextBox _displayName = InputBox();
    private readonly TextBlock _displayNameStatus = new();
    private readonly SemaphoreSlim _displayNameGate = new(1, 1);
    private string _savedDisplayName = "";
    private bool _displayNameUncertain;
    private long _displayNameRevision;
    private CancellationToken _displayNameOwner;
    private string? _displayNameProfilePath;
    private readonly Dictionary<string, string> _displayNameDrafts = new(StringComparer.Ordinal);
    private Func<string, Task<(bool Ok, string? Code, string? Error, string Saved)>>? _displayNameFixture;

    private Control DisplayNameSection()
    {
        _displayName.Name = "account_display_name";
        _displayName.MaxLength = 40;
        var section = Section("ui.account.display_name_label", Label("ui.account.display_name_hint"), _displayName, _displayNameStatus);
        _displayName.PropertyChanged += (_, e) => { if (CanEdit && e.Property == TextBox.TextProperty) _displayNameRevision++; };
        _displayName.LostFocus += (_, _) => { if (CanEdit) _ = Guarded(token => SaveDisplayNameAsync(token)); };
        _displayName.KeyDown += (_, e) => { if (e.Key == Key.Enter && CanEdit) { e.Handled = true; _ = Guarded(token => SaveDisplayNameAsync(token)); } };
        _editFlushers.Add(token => SaveDisplayNameAsync(token, requireSuccess: true));
        _profileRefresh.Add(() =>
        {
            section.IsVisible = _host.Api.IsLoggedIn;
            if (_displayNameProfilePath != null && _displayNameOwner == _profile) return;
            RememberDisplayNameDraft();
            _displayNameRevision++;
            var token = _profile; var name = ""; string? path = null;
            _host.UseProfile(token, h => { path = h.ProfileDirectory; name = h.Store.GetCoachSetting("display_name") ?? ""; h.Engine.PlayerSpokenName = name; });
            _displayNameOwner = token; _displayNameProfilePath = path;
            _savedDisplayName = name; _displayNameUncertain = path != null && _displayNameDrafts.TryGetValue(path, out _);
            _displayName.Text = _displayNameUncertain ? _displayNameDrafts[path!] : name; _displayNameStatus.Text = "";
            if (section.IsVisible && !_host.OfflineMode && !_displayNameUncertain) _ = Guarded(LoadDisplayNameAsync);
        });
        return section;
    }

    private void RememberDisplayNameDraft()
    {
        if (_displayNameProfilePath == null) return;
        var draft = _displayName.Text ?? "";
        if (_displayNameUncertain || draft.Trim() != _savedDisplayName) _displayNameDrafts[_displayNameProfilePath] = draft;
        else _displayNameDrafts.Remove(_displayNameProfilePath);
    }

    private async Task LoadDisplayNameAsync(CancellationToken token)
    {
        var revision = _displayNameRevision;
        await _displayNameGate.WaitAsync(token);
        try
        {
            Task<string?>? pending = null;
            if (!_host.UseProfile(token, h => pending = h.Api.RefreshDisplayNameAsync())) return;
            var name = await pending!;
            if (!Current(token) || revision != _displayNameRevision || name == null) return;
            if (!_host.UseProfile(token, h => { h.Store.SaveCoachSetting("display_name", name); h.Engine.PlayerSpokenName = name; })) return;
            _savedDisplayName = name; _displayNameUncertain = false;
            var previous = _refreshing; _refreshing = true;
            try { _displayName.Text = name; } finally { _refreshing = previous; }
        }
        finally { _displayNameGate.Release(); }
    }

    private async Task SaveDisplayNameAsync(CancellationToken token, bool requireSuccess = false)
    {
        if (!Current(token) || token != _profile) return;
        if (!_host.Api.IsLoggedIn && !(_host.OfflineMode && _displayNameFixture != null))
        {
            if (requireSuccess && ((_displayName.Text ?? "").Trim() != _savedDisplayName || _displayNameUncertain))
                throw new InvalidOperationException(L.Get("ui.account.rename_offline"));
            return;
        }
        await _displayNameGate.WaitAsync(token);
        try
        {
          while (true)
          {
            if (!Current(token) || token != _profile) return;
            var name = (_displayName.Text ?? "").Trim();
            if (name == _savedDisplayName && !_displayNameUncertain) return;
            if (name.Contains('@'))
            {
                var message = L.Get("ui.account.err.display_name_email"); _displayNameStatus.Text = message;
                if (requireSuccess) throw new InvalidOperationException(message);
                return;
            }
            var revision = _displayNameRevision;
            // A lost reply can still have changed the server, including during a profile switch.
            _displayNameUncertain = true;
            (bool Ok, string? Code, string? Error, string Saved) result; PitCrewApiClient? api = null;
            if (_host.OfflineMode && _displayNameFixture != null) result = await _displayNameFixture(name);
            else
            {
                Task<(bool Ok, string? Code, string? Error)>? pending = null;
                if (!_host.UseProfile(token, h => { api = h.Api; pending = api.SetDisplayNameAsync(name); })) return;
                var answer = await pending!;
                result = (answer.Ok, answer.Code, answer.Error, api!.DisplayName);
            }
            if (!Current(token) || token != _profile) return;
            if (!result.Ok)
            {
                _displayNameUncertain = true;
                var message = result.Code is "display_name_email" or "display_name_invalid"
                    ? L.Get("ui.account.err." + result.Code) : result.Error ?? L.Get("ui.account.rename_offline");
                if (revision == _displayNameRevision) _displayNameStatus.Text = message;
                if (requireSuccess && revision != _displayNameRevision) continue;
                if (requireSuccess) throw new InvalidOperationException(message);
                return;
            }
            var saved = result.Saved;
            _displayNameUncertain = true;
            var applied = false;
            if (!_host.UseProfile(token, h => { if (api == null || ReferenceEquals(api, h.Api)) { h.Store.SaveCoachSetting("display_name", saved); h.Engine.PlayerSpokenName = saved; applied = true; } }) || !applied) return;
            _savedDisplayName = saved; _displayNameUncertain = false;
            if (_displayNameProfilePath != null) _displayNameDrafts.Remove(_displayNameProfilePath);
            if (revision == _displayNameRevision)
            {
                var previous = _refreshing; _refreshing = true;
                try { _displayName.Text = saved; } finally { _refreshing = previous; }
                _displayNameStatus.Text = L.Get(saved.Length > 0 ? "ui.account.display_name_saved" : "ui.account.display_name_cleared");
                return;
            }
            if (!requireSuccess) return;
          }
        }
        finally { _displayNameGate.Release(); }
    }
}
