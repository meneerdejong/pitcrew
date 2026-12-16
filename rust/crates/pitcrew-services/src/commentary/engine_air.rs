//! Port of `CoachingEngine.Commentary.cs`: Fred hung on the coaches. He shares the air time with Jack and Carlo.
//!
//! The C# file is the `RaceCommentary.IAir` side of `CoachingEngine`. Four of its five members pass straight on to
//! parts of the engine that are not ported yet (`Speak`, `_topics.TakenByOther` and `TryClaim` on the spotter's
//! clock, `_ttsService.CutVoice`); the engine implements [`Air`](super::Air) with those when it is ported. What it
//! decides itself is when the air is clear, and that rule is here, on plain values.

/// What `CoachingEngine`'s `IsClear` reads of the engine and the voice.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct AirState {
    /// `CueWindowHolds`: Jack is counting down to a corner.
    pub cue_window_holds: bool,
    /// `SpotterHolding`: the spotter has the air.
    pub spotter_holding: bool,
    /// `(SpeechNow - _lastCoachMessage).TotalSeconds`: since a line was last handed over.
    pub seconds_since_hand_over: f64,
    /// `MinMessageInterval`: the gap between lines without sound.
    pub min_message_interval: f64,
    /// `TtsEnabled`.
    pub tts_enabled: bool,
    /// `_ttsService.SpeechAvailable`.
    pub speech_available: bool,
    /// `_ttsService.IsBusy`.
    pub tts_busy: bool,
    /// `_ttsService.SecondsSinceSpeechEnded`.
    pub seconds_since_speech_ended: f64,
}

/// `RaceCommentary.IAir.IsClear` of `CoachingEngine`.
///
/// Fred only talks when nobody just said something and Jack is not counting down. With sound, "nobody just said
/// something" means the speakers: Fred goes when the queue is empty and the last line ended a second ago. Without
/// sound (or without voices) the clock since the last hand-over stays.
pub fn air_is_clear(s: &AirState) -> bool {
    if s.cue_window_holds || s.spotter_holding {
        return false;
    }
    if !s.tts_enabled || !s.speech_available {
        return s.seconds_since_hand_over >= s.min_message_interval;
    }
    // One second of quiet is enough: a broadcast does not pause between lines.
    !s.tts_busy && s.seconds_since_speech_ended >= 1.0 && s.seconds_since_hand_over >= 1.0
}

#[cfg(test)]
mod tests {
    use super::*;

    fn state() -> AirState {
        AirState {
            cue_window_holds: false,
            spotter_holding: false,
            seconds_since_hand_over: 5.0,
            min_message_interval: 12.0,
            tts_enabled: true,
            speech_available: true,
            tts_busy: false,
            seconds_since_speech_ended: 1.0,
        }
    }

    #[test]
    fn the_air_is_clear_a_second_after_the_last_line_ended() {
        assert!(air_is_clear(&state()));
        assert!(!air_is_clear(&AirState {
            tts_busy: true,
            ..state()
        }));
        assert!(!air_is_clear(&AirState {
            seconds_since_speech_ended: 0.9,
            ..state()
        }));
        assert!(!air_is_clear(&AirState {
            seconds_since_hand_over: 0.5,
            ..state()
        }));
        assert!(!air_is_clear(&AirState {
            cue_window_holds: true,
            ..state()
        }));
        assert!(!air_is_clear(&AirState {
            spotter_holding: true,
            ..state()
        }));
    }

    #[test]
    fn without_sound_the_gap_between_lines_counts() {
        assert!(!air_is_clear(&AirState {
            tts_enabled: false,
            ..state()
        }));
        assert!(air_is_clear(&AirState {
            tts_enabled: false,
            seconds_since_hand_over: 12.0,
            ..state()
        }));
        assert!(!air_is_clear(&AirState {
            speech_available: false,
            ..state()
        }));
    }
}
