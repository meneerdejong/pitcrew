using System.Net;
using System.Text;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;

/// <summary>Deleting an account is permanent, so the whole chain runs through the real host against a fake server.</summary>
internal static class DesktopAccountTests
{
    private sealed class FakeServer : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public HttpStatusCode DeleteStatus { get; set; } = HttpStatusCode.OK;
        public string DeleteBody { get; set; } = "{\"completed\":true}";
        public int CodesLeft { get; set; } = 8;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var path = request.RequestUri!.AbsolutePath;
            lock (Requests) Requests.Add($"{request.Method} {path} {body}");
            HttpResponseMessage Json(HttpStatusCode status, string json) => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            if (path.EndsWith("/login", StringComparison.Ordinal))
            {
                var name = body.Contains("Other", StringComparison.Ordinal) ? "Other" : "Leaver";
                return Json(HttpStatusCode.OK, $"{{\"token\":\"synthetic-{name}\",\"username\":\"{name}\",\"user_id\":7}}");
            }
            if (request.Method == HttpMethod.Delete && path == "/api/profile")
                return body.Contains("right", StringComparison.Ordinal) ? Json(DeleteStatus, DeleteBody) : Json(HttpStatusCode.Forbidden, "{\"error\":\"wrong password\"}");
            if (path == "/api/account/recovery-codes")
            {
                if (request.Method == HttpMethod.Get) return Json(HttpStatusCode.OK, $"{{\"remaining\":{CodesLeft}}}");
                return body.Contains("right", StringComparison.Ordinal) ? Json(HttpStatusCode.OK, "{\"codes\":[\"AAAA-1111\",\"BBBB-2222\"]}") : Json(HttpStatusCode.Forbidden, "{\"code\":\"recovery_password_wrong\"}");
            }
            return Json(HttpStatusCode.OK, "{}");
        }
    }

    private static LinuxDesktopHost Host(string root, FakeServer server) =>
        new(root, offline: true, apiFactory: () => new PitCrewApiClient(server) { BaseUrl = "http://127.0.0.1:9" }, retentionDelay: TimeSpan.FromHours(1));

    private static TelemetryData Frame() => new()
    {
        Timestamp = DateTime.UtcNow, GameState = GameState.IngamePlaying, SessionState = SessionState.Practice, RaceState = RaceState.Racing,
        TrackName = "Track", CarName = "Car", TrackLength = 1000, Speed = 40,
    };

    public static async Task Run(string fixture, Action<string, bool, string?> check)
    {
        var root = Path.Combine(fixture, "account");
        var server = new FakeServer();
        await using var host = Host(root, server);
        var anonymousDb = host.Store.GetDatabasePath();
        var users = Path.Combine(root, "Users");

        var other = await host.LoginAsync("Other", "other-password");
        var otherFolder = host.ProfileDirectory;
        File.WriteAllText(Path.Combine(otherFolder, "keep.txt"), "another account");
        await host.LogoutAsync();
        var login = await host.LoginAsync("Leaver", "right");
        var folder = host.ProfileDirectory;
        check("The fake server signs the account in", login.Success && other.Success && host.Api.IsLoggedIn && folder.StartsWith(users, StringComparison.Ordinal), login.Error);

        var left = await host.Api.GetRecoveryCodesLeftAsync();
        var wrongCodes = await host.Api.MakeRecoveryCodesAsync("wrong");
        var codes = await host.Api.MakeRecoveryCodesAsync("right");
        check("Recovery codes need the right password", left == 8 && wrongCodes.Codes == null && wrongCodes.Reason == "recovery_password_wrong" && codes.Codes?.Count == 2, null);

        host.UpdateSettings(s => s.VoicesEnabled = false);
        var refused = await host.Api.DeleteAccountAsync("wrong");
        var failed = (server.DeleteStatus = HttpStatusCode.InternalServerError, await host.Api.DeleteAccountAsync("right")).Item2;
        server.DeleteStatus = HttpStatusCode.OK;
        check("A wrong password or a server failure deletes nothing here", refused.WrongPassword && !refused.Success && !failed.Success && !failed.WrongPassword
            && host.Api.IsLoggedIn && Directory.Exists(folder) && File.Exists(Path.Combine(folder, "credentials.json")), null);

        host.ProcessFrame(Frame(), "AMS2");
        check("A session keeps the account from being deleted", host.AccountBusy, null);
        host.ProcessFrame(new TelemetryData { GameState = GameState.Exited }, "AMS2");
        await Task.Delay(50);
        check("After the session the account can go", !host.AccountBusy, null);

        var shot = Guid.NewGuid().ToString();
        var foreign = Path.Combine(Path.GetDirectoryName(new ScreenshotService().GetScreenshotPath(shot))!, "not-a-guid.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(foreign)!);
        File.WriteAllText(foreign, "kept");
        var picture = new ScreenshotService().GetScreenshotPath(shot);
        File.WriteAllText(picture, "of this account");
        using (var conn = new System.Data.SQLite.SQLiteConnection("Data Source=" + host.Store.GetDatabasePath()))
        {
            conn.Open(); using var cmd = conn.CreateCommand();
            cmd.CommandText = $"INSERT INTO corner_passes(session_id,lap_number,corner_number,timestamp,screenshot_brake_id) VALUES(1,1,1,'2026-01-01','{shot}')";
            cmd.ExecuteNonQuery();
        }
        var profile = host.ProfileToken;
        var deleted = await host.Api.DeleteAccountAsync("right");
        var cleanup = await host.RemoveLocalAccountDataAsync("Leaver");
        check("The server's yes removes the account's folder", deleted is { Success: true, Completed: true } && cleanup == null && !Directory.Exists(folder), cleanup);
        check("It logs out into the anonymous profile", !host.Api.IsLoggedIn && host.ProfileName == "" && host.Store.GetDatabasePath() == anonymousDb && profile.IsCancellationRequested, host.ProfileName);
        check("The pointer to the profile is gone", File.ReadAllText(Path.Combine(root, "active-profile.json")).Trim() == "\"\"", null);
        check("Its own screenshots go, other files stay", !File.Exists(picture) && File.Exists(foreign), null);
        check("Another account and the anonymous data stay", File.Exists(Path.Combine(otherFolder, "keep.txt")) && File.Exists(anonymousDb), null);
        File.Delete(foreign);

        await host.LoginAsync("Leaver", "right");
        var again = host.ProfileDirectory;
        server.DeleteBody = "{\"completed\":false}"; server.DeleteStatus = HttpStatusCode.Accepted;
        var pending = await host.Api.DeleteAccountAsync("right");
        var second = await host.RemoveLocalAccountDataAsync("Leaver");
        check("A server that finishes later still clears this PC", pending is { Success: true, Completed: false } && second == null && !Directory.Exists(again), second);

        await host.LoginAsync("Leaver", "right");
        var attack = await host.RemoveLocalAccountDataAsync("../../" + Path.GetFileName(fixture));
        check("A server name cannot point outside the Users folder", Directory.Exists(fixture) && Directory.Exists(users), attack);

        var requests = string.Join("\n", server.Requests);
        check("Every request went to the fake server's address", server.Requests.Count > 0 && !requests.Contains("pitcrewdrive", StringComparison.Ordinal), null);
        check("A delete was only sent with a password", server.Requests.Where(r => r.StartsWith("DELETE", StringComparison.Ordinal)).All(r => r.Contains("password", StringComparison.Ordinal)), null);

        host.Store.ResetSyncStatus();
        var before = host.GetSyncStats();
        check("Reset sync changes only upload marks", host.ResetSync(host.ProfileToken) && host.GetSyncStats().UnsyncedSessions == before.UnsyncedSessions, null);
        check("Reset sync refuses an old profile", !host.ResetSync(profile), null);
    }
}
