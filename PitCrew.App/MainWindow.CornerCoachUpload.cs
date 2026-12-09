using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using PitCrewSharp.Core.Coaching;

namespace PitCrewSharp.App;

/// <summary>
/// Jack's corner work for the website (10 Oct 2026): the control figures, the rung of the skill ladder and a table per
/// corner, measured here (the corner coach runs in the app, the server cannot measure corners) and sent with the session.
/// Sent when a session's upload is complete and when its Jack tab is opened (sessions from before this existed), once
/// per session per run of the app.
/// </summary>
public partial class MainWindow
{
    private readonly HashSet<int> _cornerCoachSent = new();

    private async Task UploadCornerCoachAsync(int localId, int serverId)
    {
        if (!_apiClient.IsLoggedIn || serverId <= 0) return;
        lock (_cornerCoachSent) if (!_cornerCoachSent.Add(serverId)) return;
        var profileToken = _profileSync.ProfileToken;
        try
        {
            var payload = await Task.Run(() => PitCrewSharp.Services.CornerCoachPayload.Build(_localStore, localId));
            profileToken.ThrowIfCancellationRequested();
            if (payload == null) { lock (_cornerCoachSent) _cornerCoachSent.Remove(serverId); return; }
            var (ok, _) = await _apiClient.PostJsonAsync($"/api/session/{serverId}/corner-coach", payload);
            LogAction("CornerCoachUpload", $"session {serverId} (local {localId}): {(ok ? "sent" : "failed")}");
            if (!ok) lock (_cornerCoachSent) _cornerCoachSent.Remove(serverId);
        }
        catch (Exception ex)
        {
            lock (_cornerCoachSent) _cornerCoachSent.Remove(serverId);
            LogAction("CornerCoachUpload", $"session {serverId}: {ex.Message}");
        }
    }
}
