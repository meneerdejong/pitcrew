using System.Text.Json;

namespace PitCrewSharp.Services.Desktop;

/// <summary>Per-profile proposal decisions and the coach lines they change, committed as one transaction.</summary>
public static class LinuxNightProposals
{
    private const string Key = "ui_night_proposal_decisions";
    public const string ExportDirtyKey = "ui_night_export_dirty";
    public sealed class Decision
    {
        public string Status { get; set; } = "";
        public DateTime When { get; set; }
        public List<string>? PreviousOwn { get; set; }
        public List<string>? AppliedOwn { get; set; }
        public bool AppliedOwnRecorded { get; set; }
    }
    public static Dictionary<string, Decision> Read(LocalTelemetryStore store)
    {
        var json = store.GetCoachSetting(Key);
        return string.IsNullOrEmpty(json) ? new() : JsonSerializer.Deserialize<Dictionary<string, Decision>>(json) ?? new();
    }
    private static string Serialized<T>(T value) => JsonSerializer.Serialize(value);
    private static string TextKey(string coach) => coach.ToLowerInvariant() + "_coach_texts";
    private static bool Equal(IReadOnlyList<string>? a, IReadOnlyList<string>? b) => a == null ? b == null : b != null && a.SequenceEqual(b);
    private static string? Data(Dictionary<string, Dictionary<string, List<string>>> texts) => texts.Count == 0 ? "" : Serialized(texts);
    public static string Leave(LocalTelemetryStore store, NightProposal proposal)
    {
        var decisions = Read(store);
        if (decisions.TryGetValue(proposal.Id, out var existing) && existing.Status == "taken") return "taken";
        decisions[proposal.Id] = new Decision { Status = "left", When = DateTime.UtcNow };
        store.SaveCoachSettingsAtomically(new Dictionary<string, string> { [Key] = Serialized(decisions), [ExportDirtyKey] = "1" }, durable: true); return "left";
    }
    public static string Take(LocalTelemetryStore store, ResponseManager responses, NightProposal proposal)
    {
        var decisions = Read(store);
        if (decisions.TryGetValue(proposal.Id, out var existing) && existing.Status == "taken") return "taken";
        var texts = LinuxCoachTexts.Read(store, proposal.Coach);
        var old = texts.GetValueOrDefault(proposal.Lang) ?? new();
        var own = old.GetValueOrDefault(proposal.Trigger)?.ToList();
        var lines = own ?? responses.DefaultTexts(proposal.Lang, proposal.Coach, proposal.Trigger);
        var applied = lines == null ? null : NightProposalStore.Apply(lines, proposal.Current, proposal.Proposed);
        string state;
        if (!new[] { "Jack", "Carlo", "Fred" }.Contains(proposal.Coach) || !responses.GetTriggerTypes(proposal.Coach).Contains(proposal.Trigger)) state = "refused";
        else if (applied == null) state = "gone";
        else
        {
            var after = old.ToDictionary(x => x.Key, x => x.Value.ToList()); after[proposal.Trigger] = applied;
            var refused = responses.SetUserTexts(proposal.Coach, proposal.Lang, after);
            if (refused.Count != 0) { responses.SetUserTexts(proposal.Coach, proposal.Lang, old); state = "refused"; }
            else
            {
                var decision = new Decision { Status = "taken", When = DateTime.UtcNow, PreviousOwn = own, AppliedOwn = applied.ToList(), AppliedOwnRecorded = true };
                decisions[proposal.Id] = decision; texts[proposal.Lang] = after;
                try { store.SaveCoachSettingsAtomically(new Dictionary<string, string> { [TextKey(proposal.Coach)] = Data(texts)!, [Key] = Serialized(decisions), [ExportDirtyKey] = "1" }, durable: true); }
                catch { responses.SetUserTexts(proposal.Coach, proposal.Lang, old); throw; }
                return "taken";
            }
        }
        decisions[proposal.Id] = new Decision { Status = state, When = DateTime.UtcNow };
        store.SaveCoachSettingsAtomically(new Dictionary<string, string> { [Key] = Serialized(decisions), [ExportDirtyKey] = "1" }, durable: true); return state;
    }
    public static bool Undo(LocalTelemetryStore store, ResponseManager responses, NightProposal proposal)
    {
        var decisions = Read(store);
        if (!decisions.TryGetValue(proposal.Id, out var decision) || decision.Status != "taken") return false;
        var texts = LinuxCoachTexts.Read(store, proposal.Coach); var old = texts.GetValueOrDefault(proposal.Lang) ?? new();
        var current = old.GetValueOrDefault(proposal.Trigger);
        // Windows decisions predate AppliedOwn: reconstruct it, but refuse if the current text changed since.
        var before = decision.PreviousOwn ?? responses.DefaultTexts(proposal.Lang, proposal.Coach, proposal.Trigger);
        var expected = decision.AppliedOwnRecorded ? decision.AppliedOwn : before == null ? null : NightProposalStore.Apply(before, proposal.Current, proposal.Proposed);
        if (expected == null || !Equal(current, expected)) return false;
        var after = old.ToDictionary(x => x.Key, x => x.Value.ToList());
        if (decision.PreviousOwn == null) after.Remove(proposal.Trigger); else after[proposal.Trigger] = decision.PreviousOwn.ToList();
        if (responses.SetUserTexts(proposal.Coach, proposal.Lang, after).Count != 0) { responses.SetUserTexts(proposal.Coach, proposal.Lang, old); return false; }
        if (after.Count == 0) texts.Remove(proposal.Lang); else texts[proposal.Lang] = after;
        decisions.Remove(proposal.Id);
        try { store.SaveCoachSettingsAtomically(new Dictionary<string, string> { [TextKey(proposal.Coach)] = Data(texts)!, [Key] = Serialized(decisions), [ExportDirtyKey] = "1" }, durable: true); }
        catch { responses.SetUserTexts(proposal.Coach, proposal.Lang, old); throw; }
        return true;
    }
}
