namespace PitCrewSharp.Services;

/// <summary>Keep a live recording's storage until the recorder has closed that session.</summary>
public sealed class RecordingProfileSwitch
{
    public bool IsDeferred { get; private set; }

    public bool Request(int recordingSessionId) => IsDeferred = recordingSessionId > 0;

    public bool SessionCleared()
    {
        bool pending = IsDeferred;
        IsDeferred = false;
        return pending;
    }
}
