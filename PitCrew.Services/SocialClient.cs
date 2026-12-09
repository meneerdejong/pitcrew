using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace PitCrewSharp.Services;

public sealed record SocialPlayer(int Id, string Name, bool Online = false);
public sealed record FriendRequest(int Id, int UserId, string Name);
public sealed record FriendRequests(List<FriendRequest> Incoming, List<FriendRequest> Outgoing);
public sealed record SocialTeam(int Id, string Name, string Description, int OwnerId, string Owner, int Members, int ConversationId);
/// <summary>Kind "invite": the team asks this player. Kind "request": a player asks to join a team this player owns.</summary>
public sealed record TeamWaiting(int Id, string Kind, int TeamId, string TeamName, int UserId, string Name);
public sealed record MyTeams(List<SocialTeam> Teams, List<TeamWaiting> Waiting);

/// <summary>A player's page. Null parts are hidden by that player.</summary>
public sealed record PlayerPage(int Id, string Name, string Since, string Relation, int RequestId, bool SessionsHidden,
    IReadOnlyList<(string Key, string Value)>? Stats, List<string>? Teams, List<string>? Presets);

/// <summary>
/// Friends and teams (6 November 2026, server routes friend_routes and team_routes). A failed call gives null or false: the
/// screen says so, nothing here throws. The live nudges come over the signalling connection (OnSocialPush).
/// </summary>
public sealed class SocialClient(Func<string> baseUrl, Func<string?> token)
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    private async Task<(bool Ok, JsonElement Body)> SendAsync(HttpMethod method, string path, object? body = null)
    {
        try
        {
            using var request = new HttpRequestMessage(method, baseUrl().TrimEnd('/') + path);
            if (token() is { Length: > 0 } bearer) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            if (body != null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var response = await Http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            using var document = JsonDocument.Parse(text.Length == 0 ? "{}" : text);
            return (response.IsSuccessStatusCode, document.RootElement.Clone());
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            return (false, default);
        }
    }

    private static string S(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static int I(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;

    private static bool B(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.Number && v.GetInt32() != 0);

    private static List<T> Rows<T>(JsonElement body, string name, Func<JsonElement, T> one) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var rows) && rows.ValueKind == JsonValueKind.Array
            ? rows.EnumerateArray().Select(one).ToList() : new List<T>();

    private static SocialTeam Team(JsonElement t) =>
        new(I(t, "id"), S(t, "name"), S(t, "description"), I(t, "owner_id"), S(t, "owner"), I(t, "members"), I(t, "conversation_id"));

    public async Task<List<SocialPlayer>?> FindPlayersAsync(string text)
    {
        var (ok, body) = await SendAsync(HttpMethod.Get, "/api/users/search?q=" + Uri.EscapeDataString(text));
        return ok ? Rows(body, "users", u => new SocialPlayer(I(u, "id"), S(u, "username"))) : null;
    }

    public async Task<List<SocialPlayer>?> FriendsAsync()
    {
        var (ok, body) = await SendAsync(HttpMethod.Get, "/api/users/friends");
        return ok ? Rows(body, "friends", f => new SocialPlayer(I(f, "user_id"), S(f, "username"), B(f, "is_online"))) : null;
    }

    public async Task<FriendRequests?> FriendRequestsAsync()
    {
        var (ok, body) = await SendAsync(HttpMethod.Get, "/api/friends/requests");
        if (!ok) return null;
        static FriendRequest One(JsonElement r) => new(I(r, "id"), I(r, "user_id"), S(r, "username"));
        return new FriendRequests(Rows(body, "incoming", One), Rows(body, "outgoing", One));
    }

    /// <summary>"sent", "friends", or null when it failed.</summary>
    public async Task<string?> AskFriendAsync(int userId)
    {
        var (ok, body) = await SendAsync(HttpMethod.Post, "/api/friends/requests", new { target_user_id = userId });
        return ok ? S(body, "status") : null;
    }

    public async Task<bool> AcceptFriendAsync(int requestId) => (await SendAsync(HttpMethod.Post, $"/api/friends/requests/{requestId}/accept")).Ok;
    public async Task<bool> DropFriendRequestAsync(int requestId) => (await SendAsync(HttpMethod.Delete, $"/api/friends/requests/{requestId}")).Ok;
    public async Task<bool> RemoveFriendAsync(int userId) => (await SendAsync(HttpMethod.Delete, $"/api/friends/{userId}")).Ok;

    public async Task<MyTeams?> MyTeamsAsync()
    {
        var (ok, body) = await SendAsync(HttpMethod.Get, "/api/teams/mine");
        if (!ok) return null;
        return new MyTeams(Rows(body, "teams", Team), Rows(body, "waiting", w =>
            new TeamWaiting(I(w, "id"), S(w, "kind"), I(w, "team_id"), S(w, "team_name"), I(w, "user_id"), S(w, "username"))));
    }

    public async Task<List<SocialTeam>?> FindTeamsAsync(string text)
    {
        var (ok, body) = await SendAsync(HttpMethod.Get, "/api/teams?q=" + Uri.EscapeDataString(text));
        return ok ? Rows(body, "teams", Team) : null;
    }

    public async Task<List<SocialPlayer>?> TeamMembersAsync(int teamId)
    {
        var (ok, body) = await SendAsync(HttpMethod.Get, $"/api/teams/{teamId}");
        return ok && body.TryGetProperty("team", out var team)
            ? Rows(team, "member_list", m => new SocialPlayer(I(m, "user_id"), S(m, "username"))) : null;
    }

    /// <summary>"" when it worked, "name_taken", or another reason from the server.</summary>
    public async Task<string> CreateTeamAsync(string name, string description)
    {
        var (ok, body) = await SendAsync(HttpMethod.Post, "/api/teams", new { name, description });
        if (ok) return "";
        var error = body.ValueKind == JsonValueKind.Object ? S(body, "error") : "";
        return string.IsNullOrWhiteSpace(error) ? "failed" : error;
    }

    public async Task<bool> InviteAsync(int teamId, int userId) => (await SendAsync(HttpMethod.Post, $"/api/teams/{teamId}/invite", new { user_id = userId })).Ok;
    public async Task<bool> AskToJoinAsync(int teamId) => (await SendAsync(HttpMethod.Post, $"/api/teams/{teamId}/join")).Ok;

    /// <summary>"member" (an invitation was waiting), "requested", or null when it failed.</summary>
    public async Task<string?> JoinTeamAsync(int teamId)
    {
        var (ok, body) = await SendAsync(HttpMethod.Post, $"/api/teams/{teamId}/join");
        return ok ? S(body, "status") : null;
    }
    public async Task<bool> AcceptTeamAsync(int inviteId) => (await SendAsync(HttpMethod.Post, $"/api/teams/invites/{inviteId}/accept")).Ok;
    public async Task<bool> DropTeamInviteAsync(int inviteId) => (await SendAsync(HttpMethod.Delete, $"/api/teams/invites/{inviteId}")).Ok;
    public async Task<bool> LeaveAsync(int teamId) => (await SendAsync(HttpMethod.Post, $"/api/teams/{teamId}/leave")).Ok;
    public async Task<bool> RemoveMemberAsync(int teamId, int userId) => (await SendAsync(HttpMethod.Delete, $"/api/teams/{teamId}/members/{userId}")).Ok;
    public async Task<bool> DeleteTeamAsync(int teamId) => (await SendAsync(HttpMethod.Delete, $"/api/teams/{teamId}")).Ok;

    public async Task<PlayerPage?> PlayerAsync(int userId)
    {
        var (ok, body) = await SendAsync(HttpMethod.Get, $"/api/players/{userId}");
        if (!ok || !body.TryGetProperty("player", out var p)) return null;
        List<(string, string)>? stats = null;
        if (p.TryGetProperty("stats", out var s) && s.ValueKind == JsonValueKind.Object)
        {
            stats = new();
            foreach (var (key, column) in new[] { ("rating", "safety_rating"), ("level", "xp_level"), ("sessions", "sessions_completed"),
                         ("laps", "total_laps"), ("tracks", "tracks_driven"), ("cars", "cars_driven"), ("distance", "total_distance_km"),
                         ("hours", "total_drive_time_hours") })
                if (s.TryGetProperty(column, out var v) && v.ValueKind == JsonValueKind.Number)
                    stats.Add((key, Math.Round(v.GetDouble(), key == "rating" ? 2 : 0).ToString(System.Globalization.CultureInfo.CurrentCulture)));
        }
        List<string>? Names(string part) => p.TryGetProperty(part, out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(x => S(x, "name")).ToList() : null;
        return new PlayerPage(I(p, "id"), S(p, "username"), S(p, "created_at"), S(p, "relation"), I(p, "request_id"),
            B(p, "sessions_hidden"), stats, Names("teams"), Names("presets"));
    }

    public async Task<Dictionary<string, bool>?> MyPrivacyAsync()
    {
        var (ok, body) = await SendAsync(HttpMethod.Get, "/api/players/me/privacy");
        return ok && body.TryGetProperty("show", out var show)
            ? show.EnumerateObject().ToDictionary(x => x.Name, x => x.Value.ValueKind == JsonValueKind.True) : null;
    }

    public async Task<bool> SetMyPrivacyAsync(Dictionary<string, bool> show) =>
        (await SendAsync(HttpMethod.Put, "/api/players/me/privacy", new { show })).Ok;

    /// <summary>The team's voice room, opened if it was closed.</summary>
    public async Task<(int ChannelId, string Name)?> TeamVoiceAsync(int teamId)
    {
        var (ok, body) = await SendAsync(HttpMethod.Post, $"/api/teams/{teamId}/voice");
        return ok ? (I(body, "channel_id"), S(body, "name")) : null;
    }
}
