//! Port of `ProfileSyncGate.cs`: one sync at a time, with a cancellation boundary whenever its profile changes.

use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};

struct Gate {
    /// The C#'s `CancellationTokenSource`: set when the profile it belongs to changed.
    profile: Arc<AtomicBool>,
    running: bool,
}

#[derive(Clone)]
pub struct ProfileSyncGate {
    gate: Arc<Mutex<Gate>>,
}

impl Default for ProfileSyncGate {
    fn default() -> Self {
        Self::new()
    }
}

impl ProfileSyncGate {
    pub fn new() -> Self {
        Self { gate: Arc::new(Mutex::new(Gate { profile: Arc::new(AtomicBool::new(false)), running: false })) }
    }

    fn gate(&self) -> std::sync::MutexGuard<'_, Gate> {
        self.gate.lock().unwrap_or_else(|e| e.into_inner())
    }

    /// The flag of the profile of this moment (pass `Some(&*token)` as a call's `Cancel`).
    pub fn profile_token(&self) -> Arc<AtomicBool> {
        self.gate().profile.clone()
    }

    /// `None` while a sync runs.
    pub fn try_begin(&self) -> Option<Lease> {
        let mut gate = self.gate();
        if gate.running {
            return None;
        }
        gate.running = true;
        Some(Lease { owner: Some(self.clone()), token: gate.profile.clone() })
    }

    pub fn change_profile(&self) {
        let mut gate = self.gate();
        gate.profile.store(true, Ordering::SeqCst);
        gate.profile = Arc::new(AtomicBool::new(false));
    }
}

/// A running sync; dropping it (the C#'s `Dispose`) lets the next one begin.
pub struct Lease {
    owner: Option<ProfileSyncGate>,
    token: Arc<AtomicBool>,
}

impl Lease {
    pub fn token(&self) -> &Arc<AtomicBool> {
        &self.token
    }
}

impl Drop for Lease {
    fn drop(&mut self) {
        if let Some(owner) = self.owner.take() {
            owner.gate().running = false;
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn one_sync_at_a_time_and_a_profile_change_cancels_it() {
        let gate = ProfileSyncGate::new();
        let lease = gate.try_begin().expect("free");
        assert!(gate.try_begin().is_none());
        assert!(!lease.token().load(Ordering::SeqCst));
        let before = gate.profile_token();
        gate.change_profile();
        assert!(lease.token().load(Ordering::SeqCst), "the running sync is told");
        assert!(before.load(Ordering::SeqCst));
        assert!(!gate.profile_token().load(Ordering::SeqCst), "the new profile starts clean");
        assert!(gate.try_begin().is_none(), "still running until it lets go");
        drop(lease);
        let next = gate.try_begin().expect("free again");
        assert!(!next.token().load(Ordering::SeqCst));
    }
}
