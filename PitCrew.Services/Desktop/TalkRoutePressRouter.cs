namespace PitCrewSharp.Services.Desktop;

/// <summary>Keep a note-button press on the same destination until its release.</summary>
public sealed class TalkRoutePressRouter : IDisposable
{
    private readonly object _gate = new();
    private readonly Func<string> _route;
    private readonly Func<bool> _inChannel;
    private readonly Action<bool> _talk;
    private readonly Action _noChannel;
    private bool _held, _diverted, _disposed, _warned;
    private string? _routeAtPress;

    public readonly record struct Decision(bool Diverted, string? Route);

    public TalkRoutePressRouter(Func<string> route, Func<bool> inChannel, Action<bool> talk, Action noChannel)
        => (_route, _inChannel, _talk, _noChannel) = (route, inChannel, talk, noChannel);

    public static string Normalize(string? value, bool legacyEnabled) => value switch
    {
        "chat" or "coaches" or "note" or "game" => value,
        _ => legacyEnabled ? "coaches" : "note"
    };

    public static bool ShouldListen(string routeAtStart, bool wokenByCoach) =>
        wokenByCoach || routeAtStart == "coaches";

    public static VoiceNoteButtonDecision ForNoteButton(Decision decision, bool pressed, Action<VoiceNoteContext, string> remember) =>
        new(decision.Diverted, pressed && !decision.Diverted && decision.Route is { } route
            ? context => remember(context, route) : null);

    public bool Handle(bool pressed) => Decide(pressed).Diverted;

    public Decision Decide(bool pressed)
    {
        lock (_gate)
        {
            if (_disposed) return new(false, null);
            if (pressed && !_held)
            {
                _held = true;
                _routeAtPress = _route();
                var chat = _routeAtPress == "chat";
                _diverted = chat && _inChannel();
                if (chat && !_diverted && !_warned) { _warned = true; _noChannel(); }
                if (_diverted) _talk(true);
            }
            var diverted = _diverted;
            var route = _routeAtPress;
            if (!pressed && _held)
            {
                _held = false; _diverted = false;
                _routeAtPress = null;
                if (diverted) _talk(false);
            }
            return new(diverted, route);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (_diverted) _talk(false);
            _held = _diverted = false; _routeAtPress = null;
        }
    }
}
