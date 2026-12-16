//! Port of `SharedMemory/Lmu/LmuSharedMemoryLock.cs`.
//!
//! The lock protocol of Studio 397 around LMU_Data, on the reader's side.
//!
//! LMU writes LMU_Data while we read. Without the lock a frame can be half old, half new (a lap number of one update
//! with a lap time of the next). The protocol: a shared "busy" flag that goes from 0 to 1 atomically, spin a little
//! first, then wait for an event the holder sets when it lets go.
//!
//! Two deliberate differences from the example in the SDK:
//!  - Waiting is bounded. The example waits forever; a HUD that hangs because the game hangs for a moment is worse
//!    than one skipped frame.
//!  - "waiters" is lowered again on every path. In the example it stays raised after a time-out, after which the game
//!    sets the event needlessly at every unlock.
//!
//! The game itself waits for this flag too. So hold the lock as short as possible: only copy, never parse.

pub(crate) use platform::LmuSharedMemoryLock;

#[cfg(windows)]
mod platform {
    use std::ffi::c_void;
    use std::sync::atomic::{AtomicI32, Ordering};
    use std::time::{Duration, Instant};
    use windows_sys::Win32::Foundation::{CloseHandle, HANDLE};
    use windows_sys::Win32::System::Memory::{
        MapViewOfFile, OpenFileMappingW, UnmapViewOfFile, FILE_MAP_READ, FILE_MAP_WRITE, MEMORY_MAPPED_VIEW_ADDRESS,
    };
    use windows_sys::Win32::System::Threading::{OpenEventW, SetEvent, WaitForSingleObject, EVENT_MODIFY_STATE};

    const LOCK_MAP_NAME: &str = "LMU_SharedMemoryLockData";
    const LOCK_EVENT_NAME: &str = "LMU_SharedMemoryLockEvent";
    const MAX_SPINS: u32 = 4000;
    /// The standard access right to wait on a handle (winnt.h SYNCHRONIZE).
    const SYNCHRONIZE: u32 = 0x0010_0000;

    /// struct LockData { LONG waiters; LONG busy; }
    #[repr(C)]
    struct LockData {
        waiters: AtomicI32,
        busy: AtomicI32,
    }

    pub(crate) struct LmuSharedMemoryLock {
        map: HANDLE,
        data: *const LockData,
        event: HANDLE,
    }

    // SAFETY: the handles and the view are owned by this value alone and are not tied to a thread; the two fields
    // behind `data` are only touched through atomics, and waiting on or setting an event handle is safe from any
    // thread at once.
    unsafe impl Send for LmuSharedMemoryLock {}
    unsafe impl Sync for LmuSharedMemoryLock {}

    fn wide(text: &str) -> Vec<u16> {
        text.encode_utf16().chain(std::iter::once(0)).collect()
    }

    impl LmuSharedMemoryLock {
        /// Opens the lock of a running LMU, or `None` when it is not there (yet).
        pub fn try_open() -> Option<Self> {
            Self::open_named(LOCK_MAP_NAME, LOCK_EVENT_NAME)
        }

        fn open_named(map_name: &str, event_name: &str) -> Option<Self> {
            let (map_name, event_name) = (wide(map_name), wide(event_name));
            // SAFETY: `map_name` is a NUL-terminated UTF-16 string that lives through the call.
            let map = unsafe { OpenFileMappingW(FILE_MAP_READ | FILE_MAP_WRITE, 0, map_name.as_ptr()) };
            if map.is_null() {
                return None;
            }
            // SAFETY: `map` is the valid mapping handle opened above; 8 bytes is the size of LockData.
            let view = unsafe { MapViewOfFile(map, FILE_MAP_READ | FILE_MAP_WRITE, 0, 0, std::mem::size_of::<LockData>()) };
            if view.Value.is_null() {
                // SAFETY: closes the handle opened above, once.
                unsafe { CloseHandle(map) };
                return None;
            }
            // SAFETY: `event_name` is a NUL-terminated UTF-16 string that lives through the call.
            let event = unsafe { OpenEventW(SYNCHRONIZE | EVENT_MODIFY_STATE, 0, event_name.as_ptr()) };
            if event.is_null() {
                // SAFETY: releases the view and the handle made above, once each.
                unsafe {
                    UnmapViewOfFile(view);
                    CloseHandle(map);
                }
                return None;
            }
            Some(Self { map, data: view.Value as *const LockData, event })
        }

        fn data(&self) -> &LockData {
            // SAFETY: `data` points at the start of a view of at least 8 bytes that stays mapped while `self` lives.
            // A view starts on a page boundary, so it is aligned for two 32-bit integers. The game changes the same
            // two integers with interlocked operations; here they are only ever touched as atomics, which is what
            // makes sharing them between processes sound.
            unsafe { &*self.data }
        }

        fn take(&self) -> bool {
            self.data().busy.compare_exchange(0, 1, Ordering::SeqCst, Ordering::SeqCst).is_ok()
        }

        pub fn try_enter(&self, timeout_ms: u32) -> bool {
            for _ in 0..MAX_SPINS {
                if self.take() {
                    return true;
                }
                std::hint::spin_loop();
            }

            self.data().waiters.fetch_add(1, Ordering::SeqCst);
            let deadline = Instant::now() + Duration::from_millis(timeout_ms as u64);
            let entered = loop {
                if self.take() {
                    break true;
                }
                let remaining = deadline.saturating_duration_since(Instant::now()).as_millis() as u32;
                if remaining == 0 {
                    break false;
                }
                // SAFETY: `event` is the valid event handle opened in `try_open`; the wait is bounded.
                unsafe { WaitForSingleObject(self.event, remaining) };
            };
            self.data().waiters.fetch_sub(1, Ordering::SeqCst);
            entered
        }

        pub fn exit(&self) {
            self.data().busy.store(0, Ordering::SeqCst);
            if self.data().waiters.load(Ordering::SeqCst) > 0 {
                // SAFETY: `event` is the valid event handle opened in `try_open`.
                unsafe { SetEvent(self.event) };
            }
        }
    }

    impl Drop for LmuSharedMemoryLock {
        fn drop(&mut self) {
            // SAFETY: the view and the two handles were made in `try_open`, are owned by this value and are released
            // once.
            unsafe {
                UnmapViewOfFile(MEMORY_MAPPED_VIEW_ADDRESS { Value: self.data as *mut c_void });
                CloseHandle(self.event);
                CloseHandle(self.map);
            }
        }
    }

    #[cfg(test)]
    mod tests {
        use super::*;
        use crate::shared_memory::shared_memory_map::test_map::TestMap;
        use windows_sys::Win32::System::Threading::CreateEventW;

        #[test]
        fn the_lock_is_taken_once_and_waiting_is_bounded() {
            // A lock like the game's, under names of this test: 8 zero bytes and an auto-reset event.
            let data = TestMap::create("lmu_lock", 8);
            let event_name = format!("{}_event", data.name);
            let wide_name = wide(&event_name);
            // SAFETY: no security attributes, auto-reset, not signalled, a NUL-terminated name that lives through
            // the call.
            let event = unsafe { CreateEventW(std::ptr::null(), 0, 0, wide_name.as_ptr()) };
            assert!(!event.is_null());

            assert!(LmuSharedMemoryLock::open_named(&data.name, "PitCrewRustTest no such event").is_none());
            assert!(LmuSharedMemoryLock::open_named("PitCrewRustTest no such map", &event_name).is_none());
            let lock = LmuSharedMemoryLock::open_named(&data.name, &event_name).unwrap();
            let state = |lock: &LmuSharedMemoryLock| {
                (lock.data().waiters.load(Ordering::SeqCst), lock.data().busy.load(Ordering::SeqCst))
            };

            assert!(lock.try_enter(20));
            assert_eq!(state(&lock), (0, 1));
            // Held (as the game would): a second taker gives up after its time, and is no longer counted as waiting.
            let started = Instant::now();
            assert!(!lock.try_enter(20));
            // The wait counts whole milliseconds, so it gives up once less than one is left: just over 19 ms.
            assert!(started.elapsed() >= Duration::from_millis(19) && started.elapsed() < Duration::from_secs(2));
            assert_eq!(state(&lock), (0, 1));
            lock.exit();
            assert_eq!(state(&lock), (0, 0));
            assert!(lock.try_enter(0));
            lock.exit();

            // A holder that lets go while another waits wakes it through the event.
            assert!(lock.try_enter(20));
            std::thread::scope(|scope| {
                let waiter = scope.spawn(|| lock.try_enter(2000));
                // Until the waiter is counted (at most two seconds), then let go.
                for _ in 0..2000 {
                    if lock.data().waiters.load(Ordering::SeqCst) > 0 {
                        break;
                    }
                    std::thread::sleep(Duration::from_millis(1));
                }
                lock.exit();
                assert!(waiter.join().unwrap());
            });
            assert_eq!(state(&lock), (0, 1));
            lock.exit();

            drop(lock);
            // SAFETY: closes the event made above, once.
            unsafe { CloseHandle(event) };
        }
    }
}

#[cfg(not(windows))]
mod platform {
    /// Only on Windows: under Proton the lock's event lives in the game's Wine prefix, and the bridge to /dev/shm
    /// (see `SharedMemoryMap`) carries memory, not events. The reader then reads without the lock.
    pub(crate) struct LmuSharedMemoryLock(());

    impl LmuSharedMemoryLock {
        pub fn try_open() -> Option<Self> {
            None
        }

        pub fn try_enter(&self, _timeout_ms: u32) -> bool {
            true
        }

        pub fn exit(&self) {}
    }
}
