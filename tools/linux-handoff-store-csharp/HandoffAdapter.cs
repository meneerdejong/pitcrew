using PitCrewSharp.LinuxApp;
using PitCrewSharp.Services.Desktop;

// Only the fixture adapts the current UI close gate. Services has no UI dependency.
internal static class HandoffAdapter
{
    internal static Task<string> PublishAsync(this PreparedHandoff handoff, LinuxUpdatePublicationGate gate, long ticket,
        Func<Action, bool> profileGuard, Func<IReadOnlyDictionary<string, byte[]>> keys,
        Func<DateTimeOffset> clock, Func<Version> installed, CancellationToken token, Action<string>? phase = null) =>
        handoff.PublishAsync(callback => gate.TryPublish(ticket, callback, token), profileGuard, keys, clock, installed, token, phase);
}
