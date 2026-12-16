//! Port of `TeamRoomMemory.cs`: the last team room the driver used, for the one-click switch: its name, and its
//! password encrypted for this user ([`ApiKeyProtector`]: DPAPI on Windows; elsewhere an AES key of the user's own).
//! Never plain text on disk. Kept in the local settings under ui_ keys, which are never synced to the server.

use super::key_protector::{ApiKeyProtector, ProtectError};

pub struct TeamRoomMemory<G: Fn(&str) -> Option<String>, S: FnMut(&str, &str)> {
    get: G,
    set: S,
}

pub const NAME_KEY: &str = "ui_voice_team_room_name";
pub const SECRET_KEY: &str = "ui_voice_team_room_secret";

impl<G: Fn(&str) -> Option<String>, S: FnMut(&str, &str)> TeamRoomMemory<G, S> {
    /// `get` reads a local setting, `set` writes one.
    pub fn new(get: G, set: S) -> Self {
        Self { get, set }
    }

    /// The remembered room (name, password), or `None` when there is none or its password cannot be read back
    /// (another user, another PC).
    pub fn load(&self) -> Option<(String, String)> {
        let name = (self.get)(NAME_KEY).map(|n| n.trim().to_string()).filter(|n| !n.is_empty())?;
        let secret = (self.get)(SECRET_KEY).filter(|s| !s.is_empty())?;
        let password = ApiKeyProtector::unprotect(&secret);
        // Unprotect hands back what it was given when that is not its own cipher text (made for plain keys of old
        // settings).
        if password.is_empty() || password == secret {
            return None;
        }
        Some((name, password))
    }

    /// The room's name, also when its password is not readable (the dialog fills it in).
    pub fn last_name(&self) -> Option<String> {
        (self.get)(NAME_KEY).filter(|n| !n.trim().is_empty()).map(|n| n.trim().to_string())
    }

    pub fn save(&mut self, name: &str, password: &str) -> Result<(), ProtectError> {
        (self.set)(NAME_KEY, name.trim());
        (self.set)(SECRET_KEY, &ApiKeyProtector::protect(password)?);
        Ok(())
    }

    pub fn forget(&mut self) {
        (self.set)(NAME_KEY, "");
        (self.set)(SECRET_KEY, "");
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::cell::RefCell;
    use std::collections::HashMap;

    #[test]
    fn nothing_is_remembered_without_a_readable_secret() {
        let settings: RefCell<HashMap<String, String>> = RefCell::new(HashMap::new());
        let mut memory = TeamRoomMemory::new(
            |key| settings.borrow().get(key).cloned(),
            |key, value| {
                settings.borrow_mut().insert(key.to_string(), value.to_string());
            },
        );
        assert_eq!(memory.load(), None);
        assert_eq!(memory.last_name(), None);

        // A secret that is no cipher text of ours comes back as it is: not a password
        settings.borrow_mut().insert(NAME_KEY.to_string(), "  Team Rood ".to_string());
        settings.borrow_mut().insert(SECRET_KEY.to_string(), "plain".to_string());
        assert_eq!(memory.load(), None);
        assert_eq!(memory.last_name().as_deref(), Some("Team Rood"));

        memory.forget();
        assert_eq!(settings.borrow()[NAME_KEY], "");
        assert_eq!(settings.borrow()[SECRET_KEY], "");
        assert_eq!(memory.last_name(), None);
    }
}
