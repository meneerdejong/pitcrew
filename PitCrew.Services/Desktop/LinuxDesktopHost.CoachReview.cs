using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Runtime.InteropServices;

namespace PitCrewSharp.Services.Desktop;

public sealed record CoachReviewLine(string Coach, string Trigger, string Language, string Text);
public sealed record CoachReviewBatch(string Id, List<CoachReviewLine> Lines, bool Attempted = false);
public sealed record CoachReviewResult(bool Success, int Submitted, string Reason);

public sealed partial class LinuxDesktopHost
{
    private sealed class CoachReviewState
    {
        public HashSet<string> Submitted { get; set; } = new(StringComparer.Ordinal);
        public CoachReviewBatch? Pending { get; set; }
    }
    private readonly SemaphoreSlim _coachReviewSend = new(1, 1);
    private string CoachReviewPath => Path.Combine(_profileDirectory, "coach_review.json");

    // The app can be open more than once. Keep the lock file (do not unlink it) so every process locks the same inode.
    private FileStream LockCoachReview()
    {
        var path = CoachReviewPath + ".lock";
        var until = DateTime.UtcNow.AddSeconds(3);
        while (true)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (DateTime.UtcNow < until) { Thread.Sleep(25); }
        }
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)] private static extern int OpenReviewDirectory(string path, int flags);
    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)] private static extern int SyncReviewDirectory(int fd);
    [DllImport("libc", EntryPoint = "close", SetLastError = true)] private static extern int CloseReviewDirectory(int fd);

    // File data AND the atomic rename must reach stable storage before a POST can be attempted.
    private void WriteCoachReview(CoachReviewState state)
    {
        var path = CoachReviewPath; var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, state);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, true);
            if (OperatingSystem.IsLinux())
            {
                const int oDirectory = 0x10000, oCloexec = 0x80000;
                var fd = OpenReviewDirectory(Path.GetDirectoryName(path)!, oDirectory | oCloexec);
                if (fd < 0) throw new IOException("Cannot open coach review directory for sync", new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
                try { if (SyncReviewDirectory(fd) != 0) throw new IOException("Cannot sync coach review directory", new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error())); }
                finally { CloseReviewDirectory(fd); }
            }
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private CoachReviewState ReadCoachReview()
    {
        if (!File.Exists(CoachReviewPath)) return new();
        var state = JsonSerializer.Deserialize<CoachReviewState>(File.ReadAllText(CoachReviewPath))
                    ?? throw new InvalidDataException("Invalid coach review state");
        if (state.Submitted == null || (state.Pending != null &&
            (state.Pending.Id == null || state.Pending.Id.Length != 32 || state.Pending.Lines == null || state.Pending.Lines.Count == 0 ||
             state.Pending.Lines.Any(x => x == null || x.Coach == null || x.Trigger == null || x.Language == null || x.Text == null))))
            throw new InvalidDataException("Invalid coach review state");
        return state;
    }

    private static string CoachReviewKey(CoachReviewLine line) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[] { line.Coach, line.Trigger, line.Language, line.Text }))));

    /// <summary>Freeze the exact per-profile lines for an explicit preview. This does not contact the server.</summary>
    public CoachReviewBatch? PrepareCoachReview(CancellationToken profile)
    {
        lock (_state)
        {
            if (_disposed || profile.IsCancellationRequested || profile != ProfileToken || OfflineMode || !_api.IsLoggedIn) return null;
            using var processLock = LockCoachReview();
            var state = ReadCoachReview();
            if (state.Pending != null) return state.Pending;
            var result = new List<CoachReviewLine>();
            // Includes the request envelope and JSON escaping, well below the proxy's 10 MB limit.
            const int maxBodyBytes = 512_000;
            var bodyBytes = JsonSerializer.SerializeToUtf8Bytes(new { request_id = new string('0', 32), responses = Array.Empty<object>() }).Length;
            var full = false;
            var seen = new HashSet<string>(state.Submitted, StringComparer.Ordinal);
            foreach (var coach in new[] { "Jack", "Carlo", "Fred" })
                foreach (var (language, triggers) in LinuxCoachTexts.Read(Store, coach).OrderBy(x => x.Key, StringComparer.Ordinal))
                    foreach (var (trigger, texts) in triggers.OrderBy(x => x.Key, StringComparer.Ordinal))
                    {
                        if (full) break;
                        var defaults = Responses.DefaultTexts(language, coach, trigger) ?? Responses.DefaultTexts("en", coach, trigger) ?? [];
                        foreach (var text in texts.Select(x => x.Trim()).Where(x => x.Length > 0))
                        {
                            if (defaults.Contains(text)) continue;
                            if (coach.Length > 20 || trigger.Length > 80 || language.Length > 5 || text.Length > 2000)
                                throw new InvalidDataException("Coach response exceeds server limits");
                            var line = new CoachReviewLine(coach, trigger, language, text);
                            if (!seen.Add(CoachReviewKey(line))) continue;
                            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { coach = line.Coach, trigger_type = line.Trigger, lang = line.Language, response_text = line.Text }).Length;
                            if (result.Count == 10000 || bodyBytes + bytes + (result.Count == 0 ? 0 : 1) > maxBodyBytes) { full = true; break; }
                            result.Add(line); bodyBytes += bytes + (result.Count == 1 ? 0 : 1);
                        }
                    }
            if (result.Count == 0) return null;
            if (result.Count > 10000) throw new InvalidDataException("Too many coach responses");
            state.Pending = new CoachReviewBatch(Guid.NewGuid().ToString("N"), result);
            WriteCoachReview(state); // durable before the first network attempt
            return state.Pending;
        }
    }

    /// <summary>A preview can be discarded only before any process has started a network attempt.</summary>
    public bool CancelCoachReviewPreview(CancellationToken profile, string expectedId)
    {
        lock (_state)
        {
            if (_disposed || profile.IsCancellationRequested || profile != ProfileToken) return false;
            using var processLock = LockCoachReview();
            var state = ReadCoachReview();
            if (state.Pending == null || state.Pending.Id != expectedId || state.Pending.Attempted) return false;
            state.Pending = null;
            WriteCoachReview(state);
            return true;
        }
    }

    /// <summary>Send only the exact preview, explicitly requested. An uncertain response keeps the same retry ID.</summary>
    public async Task<CoachReviewResult> SubmitCoachReviewAsync(CancellationToken profile, string expectedId)
    {
        await _coachReviewSend.WaitAsync(profile);
        try
        {
            CoachReviewBatch batch; PitCrewApiClient api;
            lock (_state)
            {
                if (_disposed || profile.IsCancellationRequested || profile != ProfileToken || OfflineMode || !_api.IsLoggedIn)
                    return new(false, 0, "profile");
                using var processLock = LockCoachReview();
                var pending = ReadCoachReview().Pending;
                if (pending == null || pending.Id != expectedId) return new(false, 0, "preview");
                batch = pending; api = _api;
            }
            if (!batch.Attempted)
            {
                // A legacy server cannot accept this safe protocol. A failed probe changes no local state.
                var (capStatus, capability) = await api.GetJsonWithStatusAsync("/api/coaching/responses/submit-idempotent");
                if (capStatus != 200 || capability is not { ValueKind: JsonValueKind.Object } cap ||
                    !cap.TryGetProperty("protocol", out var protocol) || protocol.ValueKind != JsonValueKind.String ||
                    protocol.GetString() != "coach-review-idempotent-v1")
                {
                    // Another process can start sending this same preview while this GET is in flight.
                    // Only an unchanged, unattempted batch permits saying that nothing was sent.
                    lock (_state)
                    {
                        if (_disposed || profile.IsCancellationRequested || profile != ProfileToken || !ReferenceEquals(api, _api))
                            return new(false, 0, "profile");
                        using var processLock = LockCoachReview();
                        var pending = ReadCoachReview().Pending;
                        if (pending == null || pending.Id != expectedId || pending.Attempted)
                            return new(false, 0, "unconfirmed");
                        return new(false, 0, capStatus == 404 ? "unsupported" : "unavailable");
                    }
                }
            }
            lock (_state)
            {
                if (_disposed || profile.IsCancellationRequested || profile != ProfileToken || !ReferenceEquals(api, _api))
                    return new(false, 0, "profile");
                using var processLock = LockCoachReview();
                var state = ReadCoachReview(); var pending = state.Pending;
                if (pending == null || pending.Id != expectedId) return new(false, 0, "preview");
                // This fsync completes before any HTTP submission; a crash leaves the same retry ID on disk.
                batch = pending with { Attempted = true };
                state.Pending = batch; WriteCoachReview(state);
            }
            var (status, body) = await api.PostJsonWithStatusAsync("/api/coaching/responses/submit-idempotent", new
            {
                request_id = batch.Id,
                responses = batch.Lines.Select(x => new { coach = x.Coach, trigger_type = x.Trigger, lang = x.Language, response_text = x.Text }).ToArray()
            });
            if (status != 200 || body is not { ValueKind: JsonValueKind.Object } response ||
                !response.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True ||
                !response.TryGetProperty("request_id", out var id) || id.ValueKind != JsonValueKind.String || id.GetString() != batch.Id ||
                !response.TryGetProperty("submitted", out var count) || count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out var n) || n != batch.Lines.Count)
                return new(false, 0, "unconfirmed");
            lock (_state)
            {
                if (_disposed || profile.IsCancellationRequested || profile != ProfileToken || !ReferenceEquals(api, _api))
                    return new(false, 0, "profile");
                using var processLock = LockCoachReview();
                var state = ReadCoachReview();
                if (state.Pending?.Id != batch.Id)
                    return state.Pending == null && batch.Lines.All(line => state.Submitted.Contains(CoachReviewKey(line)))
                        ? new(true, batch.Lines.Count, "") : new(false, 0, "preview");
                foreach (var line in batch.Lines) state.Submitted.Add(CoachReviewKey(line));
                state.Pending = null;
                WriteCoachReview(state);
            }
            return new(true, batch.Lines.Count, "");
        }
        finally { _coachReviewSend.Release(); }
    }
}
