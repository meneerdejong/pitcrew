//! Port of `Replay/ReplayMode.cs`.

use std::sync::Mutex;

use pitcrew_core::championship::DotNetRandom;

struct Mode {
    active: bool,
    seed: i32,
    shared: Option<DotNetRandom>,
}

static MODE: Mutex<Mode> = Mutex::new(Mode {
    active: false,
    seed: 0,
    shared: None,
});

fn mode() -> std::sync::MutexGuard<'static, Mode> {
    MODE.lock().unwrap_or_else(|poisoned| poisoned.into_inner())
}

/// The app is replaying recorded sessions (`PitCrew.exe --replay`) instead of reading a game.
///
/// The coaches pick lines and wordings at random, so two runs of the same replay never said the same: no way to tell
/// a change from chance. In a replay their randomness starts from a fixed seed, so the same recording gives the same
/// lines every run. Outside a replay nothing changes.
pub struct ReplayMode;

impl ReplayMode {
    pub fn active() -> bool {
        mode().active
    }

    /// Before the coaches are made (their random numbers are made with them). The C# default seed is 1.
    pub fn start(seed: i32) {
        let mut mode = mode();
        mode.active = true;
        mode.seed = seed;
        mode.shared = Some(DotNetRandom::new(seed));
    }

    /// A coach's own random numbers: the replay's seed in a replay, else fresh ones as always (`new Random()`,
    /// which .NET seeds itself; here from the clock).
    pub fn new_random() -> DotNetRandom {
        let mode = mode();
        if mode.active {
            DotNetRandom::new(mode.seed)
        } else {
            DotNetRandom::from_clock()
        }
    }

    /// Instead of `Random.Shared`: the replay's shared random numbers in a replay, else the process's own.
    pub fn with_shared<T>(draw: impl FnOnce(&mut DotNetRandom) -> T) -> T {
        let mut mode = mode();
        draw(mode.shared.get_or_insert_with(DotNetRandom::from_clock))
    }
}
