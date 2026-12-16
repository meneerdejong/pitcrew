//! Port of `RecordingProfileSwitch.cs`.

/// Keep a live recording's storage until the recorder has closed that session.
#[derive(Debug, Default)]
pub struct RecordingProfileSwitch {
    deferred: bool,
}

impl RecordingProfileSwitch {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn is_deferred(&self) -> bool {
        self.deferred
    }

    pub fn request(&mut self, recording_session_id: i32) -> bool {
        self.deferred = recording_session_id > 0;
        self.deferred
    }

    pub fn session_cleared(&mut self) -> bool {
        std::mem::take(&mut self.deferred)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_switch_waits_for_the_recording_to_close() {
        let mut switch = RecordingProfileSwitch::new();
        assert!(!switch.request(0) && !switch.is_deferred());
        assert!(!switch.session_cleared());
        assert!(switch.request(7) && switch.is_deferred());
        assert!(switch.session_cleared());
        assert!(!switch.is_deferred() && !switch.session_cleared());
    }
}
