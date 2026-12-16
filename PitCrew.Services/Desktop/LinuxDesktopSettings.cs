namespace PitCrewSharp.Services.Desktop;

/// <summary>Desktop preferences; credentials and AI keys use their existing encrypted profile stores.</summary>
public sealed class LinuxDesktopSettings
{
    public string Language { get; set; } = "en";
    public string Game { get; set; } = "Auto";
    public string HudMode { get; set; } = "Auto";
    public bool VoicesEnabled { get; set; } = true;
    public bool JackCountdownEnabled { get; set; } = true;
    /// <summary>The brake trainer's beeps count down instead of Jack (one choice on the card, as on Windows).</summary>
    public bool BrakeBeeps { get; set; }
    /// <summary>The beeps' volume next to the coaches', 10 to 200 percent.</summary>
    public int BeepVolume { get; set; } = 100;
    /// <summary>The brake meter on top of the HUD.</summary>
    public bool BrakeMeter { get; set; }
    /// <summary>Jack's short explanations (CornerCoachOptions.Brief): the corner and the one thing, no background.</summary>
    public bool JackBrief { get; set; }
    /// <summary>Jack's count-down earlier (positive) or later, in milliseconds, -300 to 300 (CornerCoachOptions.CueShift).</summary>
    public int JackCueShiftMs { get; set; }
    public Dictionary<string, int> CoachFrequencies { get; set; } = new(StringComparer.Ordinal);
    public bool JackEnabled { get; set; } = true;
    public bool CarloEnabled { get; set; } = true;
    public bool FredEnabled { get; set; } = true;
    public bool SpotterEnabled { get; set; } = true;
    /// <summary>The glow where the cars around you are, apart from Carlo's spoken calls (13 December 2026).</summary>
    public bool SpotterGlow { get; set; } = true;
    public bool AutoSync { get; set; } = true;
    public float Volume { get; set; } = 0.8f;
    public int OutputDevice { get; set; } = -1;
    public int InputDevice { get; set; } = -1;
    public string InputDeviceName { get; set; } = "";
    public string OutputDeviceName { get; set; } = "";
    public bool AlwaysOnTop { get; set; } = true;
    public bool DuckGame { get; set; }
    public int DuckDepth { get; set; } = 50;
    public bool TalkBackEnabled { get; set; } = true;
    public string TalkRoute { get; set; } = "coaches";
    public bool WakeWordEnabled { get; set; }
    public bool VoiceNoteUsePtt { get; set; } = true;
    public string VoiceNoteKey { get; set; } = "";
    /// <summary>The key that opens the game's own chat: one character, or an X key name ("F2", "Return").</summary>
    public string GameChatKey { get; set; } = "";
    public string VoiceMode { get; set; } = "ptt";
    public string PushToTalkKey { get; set; } = "V";
    public int? PushToTalkButton { get; set; }
    public Guid PushToTalkDevice { get; set; }
    public string PushToTalkDeviceName { get; set; } = "";
    public Dictionary<string, string> CoachVoices { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, float> CoachSpeeds { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, float> CoachPitches { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> GameFolders { get; set; } = new(StringComparer.Ordinal);
}
