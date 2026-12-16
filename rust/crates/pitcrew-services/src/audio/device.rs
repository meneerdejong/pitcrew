//! Shared-mode microphone and output streams. A live stream reopens on the system default
//! when the selected endpoint vanishes, and follows changes made in Sound settings.
pub(crate) mod host;
use super::routing::{self, Level};
use miniaudio_sys as ma;
use std::{
    ffi::{c_int, c_void},
    panic::{catch_unwind, AssertUnwindSafe},
    ptr, slice,
    sync::{
        atomic::{AtomicBool, AtomicU64, AtomicUsize, Ordering},
        mpsc, Arc,
    },
    thread,
    time::{Duration, Instant},
};
enum Callback {
    Capture16(Box<dyn FnMut(&[i16]) + Send>),
    CaptureFloat(Box<dyn FnMut(&[f32]) + Send>),
    Play16(Box<dyn FnMut(&mut [i16]) + Send>),
    PlayFloat(Box<dyn FnMut(&mut [f32]) + Send>),
}
struct State {
    callback: Callback,
    frames: Arc<AtomicU64>,
    cancelled: Arc<AtomicBool>,
    channels: usize,
}
struct Stream {
    // Made, started and freed by native/audio_shim.c (see host.rs for why).
    raw: *mut host::shim::Device,
    _context: host::Context,
}
impl Stream {
    // State stays pinned on the owning thread until every stream has uninitialized its callback.
    fn open(
        rate: u32,
        channels: u32,
        state: &mut State,
        requested: Option<&routing::Endpoint>,
    ) -> Option<Self> {
        let mut context = host::Context::open().ok()?;
        let (kind, format) = match state.callback {
            Callback::Capture16(_) => (ma::ma_device_type_capture, ma::ma_format_s16),
            Callback::CaptureFloat(_) => (ma::ma_device_type_capture, ma::ma_format_f32),
            Callback::Play16(_) => (ma::ma_device_type_playback, ma::ma_format_s16),
            Callback::PlayFloat(_) => (ma::ma_device_type_playback, ma::ma_format_f32),
        };
        let choices = if requested.is_some() {
            context
                .endpoints()
                .ok()
                .map(|(i, o)| {
                    if kind == ma::ma_device_type_capture {
                        i
                    } else {
                        o
                    }
                })
                .unwrap_or_default()
        } else {
            vec![]
        };
        let user: *mut c_void = ptr::from_mut(&mut *state).cast();
        let raw = host::select(requested, &choices, |id| {
            let id: *const c_void = id.map_or(ptr::null(), |id| ptr::from_ref(id).cast());
            let raw = unsafe {
                host::shim::pc_ma_device_open(
                    context.ptr(),
                    c_int::from(kind == ma::ma_device_type_capture),
                    format as c_int,
                    channels,
                    rate,
                    id,
                    process,
                    user,
                )
            };
            (!raw.is_null()).then_some(raw)
        })?;
        Some(Self {
            raw,
            _context: context,
        })
    }
}
impl Drop for Stream {
    fn drop(&mut self) {
        unsafe { host::shim::pc_ma_device_close(self.raw) };
    }
}
/// A Voice Lab recording may explicitly choose its own microphone. All other
/// streams keep following the profile (including temporary VR routing).
enum Route {
    Shared(Level),
    Microphone(routing::Endpoint),
}
impl Route {
    fn microphone(endpoint: Option<routing::Endpoint>) -> Self {
        endpoint
            .map(Self::Microphone)
            .unwrap_or(Self::Shared(Level::Mic))
    }
    fn preferred(&self) -> Option<routing::Endpoint> {
        match self {
            Self::Shared(level) => routing::selected(*level),
            Self::Microphone(endpoint) => Some(endpoint.clone()),
        }
    }
}

pub struct Device {
    stop: mpsc::Sender<()>,
    cancelled: Arc<AtomicBool>,
}
impl Device {
    pub fn capture_i16(rate: u32, cb: impl FnMut(&[i16]) + Send + 'static) -> Result<Self, ()> {
        Self::capture_i16_on(rate, None, cb)
    }
    pub fn capture_i16_on(
        rate: u32,
        microphone: Option<routing::Endpoint>,
        mut cb: impl FnMut(&[i16]) + Send + 'static,
    ) -> Result<Self, ()> {
        let mut scratch = [0; 2048];
        Self::open(
            rate,
            1,
            Route::microphone(microphone),
            Callback::Capture16(Box::new(move |input| {
                let gain = routing::gain(Level::Mic);
                if gain == 1. {
                    cb(input);
                    return;
                }
                for block in input.chunks(scratch.len()) {
                    for (a, b) in scratch.iter_mut().zip(block) {
                        *a = scaled(*b, gain);
                    }
                    cb(&scratch[..block.len()]);
                }
            })),
        )
    }
    pub fn capture_f32(rate: u32, mut cb: impl FnMut(&[f32]) + Send + 'static) -> Result<Self, ()> {
        let mut scratch = [0.; 2048];
        Self::open(
            rate,
            1,
            Route::Shared(Level::Mic),
            Callback::CaptureFloat(Box::new(move |input| {
                let gain = routing::gain(Level::Mic);
                if gain == 1. {
                    cb(input);
                    return;
                }
                for block in input.chunks(scratch.len()) {
                    for (a, b) in scratch.iter_mut().zip(block) {
                        *a = (*b * gain).clamp(-1., 1.);
                    }
                    cb(&scratch[..block.len()]);
                }
            })),
        )
    }
    pub fn playback_i16(
        rate: u32,
        mut cb: impl FnMut(&mut [i16]) + Send + 'static,
    ) -> Result<Self, ()> {
        Self::open(
            rate,
            1,
            Route::Shared(Level::Chat),
            Callback::Play16(Box::new(move |out| {
                cb(out);
                let gain = routing::gain(Level::Chat);
                if gain != 1. {
                    for s in out {
                        *s = scaled(*s, gain);
                    }
                }
            })),
        )
    }
    pub fn playback_f32(
        rate: u32,
        cb: impl FnMut(&mut [f32]) + Send + 'static,
    ) -> Result<Self, ()> {
        Self::coach_output(rate, 1, cb)
    }
    pub(super) fn coach_output(
        rate: u32,
        channels: u32,
        mut cb: impl FnMut(&mut [f32]) + Send + 'static,
    ) -> Result<Self, ()> {
        Self::open(
            rate,
            channels,
            Route::Shared(Level::Coach),
            Callback::PlayFloat(Box::new(move |out| {
                cb(out);
                let gain = routing::gain(Level::Coach);
                if gain != 1. {
                    for sample in &mut *out {
                        *sample = (*sample * gain).clamp(-1., 1.);
                    }
                }
                super::mark_game_duck_audio(out);
            })),
        )
    }
    /// The caller records telemetry. Never wait here for a sound server or driver,
    /// including when a closed game drops the handle during a pending open.
    pub(super) fn cue_output(
        rate: u32,
        cb: impl FnMut(&mut [f32]) + Send + 'static,
    ) -> Result<(Self, mpsc::Receiver<bool>), ()> {
        // CueOutput marks speech for game ducking before it adds trainer tones.
        Self::begin(
            rate,
            1,
            Route::Shared(Level::Coach),
            Callback::PlayFloat(Box::new(cb)),
            &CUES,
        )
    }

    fn open(rate: u32, channels: u32, route: Route, callback: Callback) -> Result<Self, ()> {
        let (device, result) = Self::begin(rate, channels, route, callback, &OTHER)?;
        // Speech, voice chat and microphone consumers need a definite answer.
        // A missing driver must also be interruptible during app/profile shutdown.
        if result.recv_timeout(Duration::from_secs(3)).ok() == Some(true) {
            Ok(device)
        } else {
            Err(())
        }
    }

    fn begin(
        rate: u32,
        channels: u32,
        route: Route,
        callback: Callback,
        slots: &'static OpenSlots,
    ) -> Result<(Self, mpsc::Receiver<bool>), ()> {
        if channels == 0 || channels > 32 || rate == 0 {
            return Err(());
        }
        let permit = slots.acquire().ok_or(())?;
        let cancelled = Arc::new(AtomicBool::new(false));
        let closed = cancelled.clone();
        let (stop, commands) = mpsc::channel();
        let (ready, result) = mpsc::sync_channel(1);
        // Only this thread owns the native stream, context and callback data.
        // In particular a driver can block in close as well as in open.
        thread::Builder::new()
            .name("pitcrew-sound-device".into())
            .spawn(move || {
                let heartbeat = Arc::new(AtomicU64::new(0));
                let mut state = Box::new(State {
                    callback,
                    frames: heartbeat.clone(),
                    cancelled: closed.clone(),
                    channels: channels as usize,
                });
                let mut requested = route.preferred();
                let mut stream = Stream::open(rate, channels, &mut state, requested.as_ref());
                drop(permit);
                if ready.send(stream.is_some()).is_err() || stream.is_none() {
                    return;
                }
                let mut active = Activity::new(Instant::now());
                let mut retry = Instant::now();
                while let Err(mpsc::RecvTimeoutError::Timeout) =
                    commands.recv_timeout(Duration::from_millis(250))
                {
                    let preference = route.preferred();
                    let now = Instant::now();
                    let changed = preference != requested;
                    let dead = active.stalled(now, heartbeat.load(Ordering::Acquire));
                    if !changed
                        && !(stream.is_some() && dead)
                        && !(stream.is_none() && now >= retry)
                    {
                        continue;
                    }
                    let Some(_permit) = slots.acquire() else {
                        continue;
                    };
                    drop(stream.take());
                    if closed.load(Ordering::Acquire) {
                        break;
                    }
                    // A stale OS endpoint may still be listed after it stops issuing callbacks.
                    // Retry the default directly until the settings change or the stream is reopened.
                    stream = Stream::open(
                        rate,
                        channels,
                        &mut state,
                        if changed { preference.as_ref() } else { None },
                    );
                    requested = preference;
                    active = Activity::new(now);
                    retry = now + Duration::from_secs(2);
                }
            })
            .map_err(|_| ())?;
        Ok((Self { stop, cancelled }, result))
    }
}

/// A stuck native call cannot be killed safely. Limit concurrent attempts
/// across session changes and repeated previews, independently of live streams.
/// Non-cue users include speaker, chat, capture and the speech output.
struct OpenSlots {
    active: AtomicUsize,
    limit: usize,
}
static CUES: OpenSlots = OpenSlots::new(1);
static OTHER: OpenSlots = OpenSlots::new(4);
struct Permit<'a>(&'a OpenSlots);
impl OpenSlots {
    const fn new(limit: usize) -> Self {
        Self {
            active: AtomicUsize::new(0),
            limit,
        }
    }
    fn acquire(&self) -> Option<Permit<'_>> {
        self.active
            .try_update(Ordering::AcqRel, Ordering::Acquire, |n| {
                (n < self.limit).then_some(n + 1)
            })
            .ok()
            .map(|_| Permit(self))
    }
}
impl Drop for Permit<'_> {
    fn drop(&mut self) {
        self.0.active.fetch_sub(1, Ordering::Release);
    }
}

fn scaled(v: i16, g: f32) -> i16 {
    (f32::from(v) * g).round() as i16
}
struct Activity {
    frames: u64,
    progress: Instant,
}
impl Activity {
    fn new(now: Instant) -> Self {
        Self {
            frames: 0,
            progress: now,
        }
    }
    fn stalled(&mut self, now: Instant, frames: u64) -> bool {
        if frames != self.frames {
            self.frames = frames;
            self.progress = now;
        }
        now.saturating_duration_since(self.progress) >= Duration::from_secs(2)
    }
}
impl Drop for Device {
    fn drop(&mut self) {
        // An open may still complete after its caller timed out. Suppress stale
        // playback and microphone input immediately, even during native teardown.
        self.cancelled.store(true, Ordering::Release);
        let _ = self.stop.send(());
    }
}
unsafe extern "C" fn process(
    dev: *mut host::shim::Device,
    out: *mut c_void,
    input: *const c_void,
    frames: u32,
) {
    if dev.is_null() {
        return;
    }
    process_state(
        host::shim::pc_ma_device_user_data(dev).cast(),
        out,
        input,
        frames,
    );
}
unsafe fn process_state(state: *mut State, out: *mut c_void, input: *const c_void, frames: u32) {
    if frames == 0 {
        return;
    }
    let Some(state) = state.as_mut() else {
        return;
    };
    let count = frames as usize * state.channels;
    if state.cancelled.load(Ordering::Acquire) {
        if !out.is_null() {
            match &state.callback {
                Callback::Play16(_) => slice::from_raw_parts_mut(out.cast::<i16>(), count).fill(0),
                Callback::PlayFloat(_) => {
                    slice::from_raw_parts_mut(out.cast::<f32>(), count).fill(0.)
                }
                _ => {}
            }
        }
        return;
    }
    state.frames.fetch_add(u64::from(frames), Ordering::Release);
    // The configuration fixes channels and sample type. Buffers belong to miniaudio for this callback.
    match &mut state.callback {
        Callback::Capture16(f) if !input.is_null() => {
            let _ = catch_unwind(AssertUnwindSafe(|| {
                f(slice::from_raw_parts(input.cast(), count))
            }));
        }
        Callback::CaptureFloat(f) if !input.is_null() => {
            let _ = catch_unwind(AssertUnwindSafe(|| {
                f(slice::from_raw_parts(input.cast(), count))
            }));
        }
        Callback::Play16(f) if !out.is_null() => {
            let o = slice::from_raw_parts_mut(out.cast(), count);
            if catch_unwind(AssertUnwindSafe(|| f(o))).is_err() {
                o.fill(0);
            }
        }
        Callback::PlayFloat(f) if !out.is_null() => {
            let o = slice::from_raw_parts_mut(out.cast(), count);
            if catch_unwind(AssertUnwindSafe(|| f(o))).is_err() {
                o.fill(0.);
            }
        }
        _ => (),
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn voice_lab_can_pin_its_own_input_or_follow_the_shared_mic() {
        let endpoint = routing::Endpoint {
            id: "lab".into(),
            name: "USB".into(),
        };
        let other = routing::Endpoint {
            id: "chat".into(),
            name: "USB".into(),
        };
        assert!(matches!(Route::microphone(None), Route::Shared(Level::Mic)));
        let lab = Route::microphone(Some(endpoint.clone()));
        let inputs = [(other, 1), (endpoint, 2)];
        let choose = |devices: &[(routing::Endpoint, i32)]| {
            host::select(lab.preferred().as_ref(), devices, |id| {
                Some(id.copied().unwrap_or(0))
            })
        };
        assert_eq!(choose(&inputs), Some(2));
        assert_eq!(choose(&inputs[..1]), Some(0));
        assert_eq!(choose(&inputs), Some(2));
    }
    #[test]
    fn a_disappearing_selected_endpoint_opens_the_default_and_stalled_streams_are_detected() {
        let preferred = routing::Endpoint {
            id: "real-device".into(),
            name: "USB".into(),
        };
        let devices = [(preferred.clone(), 1)];
        let mut opens = vec![];
        assert_eq!(
            host::select(Some(&preferred), &devices, |id| {
                opens.push(id.copied());
                if id.is_some() {
                    None
                } else {
                    Some(3)
                }
            }),
            Some(3)
        );
        assert_eq!(opens, [Some(1), None]);
        assert_eq!(
            host::select(Some(&preferred), &[] as &[(routing::Endpoint, u8)], |id| {
                Some(id.copied())
            }),
            Some(None)
        );
        let now = Instant::now();
        let mut check = Activity::new(now);
        assert!(!check.stalled(now + Duration::from_secs(1), 128));
        assert!(!check.stalled(now + Duration::from_secs(2), 128));
        assert!(check.stalled(now + Duration::from_secs(3), 128));
        assert!(!check.stalled(now + Duration::from_secs(4), 256));
    }
    #[test]
    fn native_callback_respects_stereo_frame_size_and_gains_saturate() {
        let mut state = State {
            channels: 2,
            frames: Arc::new(AtomicU64::new(0)),
            cancelled: Arc::new(AtomicBool::new(false)),
            callback: Callback::Play16(Box::new(|o| o.fill(1234))),
        };
        let mut out = [0i16; 5];
        unsafe {
            process_state(
                ptr::from_mut(&mut state),
                out.as_mut_ptr().cast(),
                ptr::null(),
                2,
            );
        }
        assert_eq!(out, [1234, 1234, 1234, 1234, 0]);
        assert_eq!(scaled(20000, 2.), 32767);
        assert_eq!(scaled(-20000, 2.), -32768);
        assert_eq!(scaled(9000, 0.), 0);
    }

    #[test]
    fn one_stalled_cue_open_cannot_launch_a_new_thread_per_retry() {
        let slots = OpenSlots::new(1);
        let permit = slots.acquire().unwrap();
        for _ in 0..100 {
            assert!(slots.acquire().is_none());
        }
        drop(permit);
        assert!(slots.acquire().is_some());
    }

    #[test]
    fn cancelled_device_discards_late_microphone_and_silences_late_playback() {
        let (stop, rx) = mpsc::channel();
        let cancelled = Arc::new(AtomicBool::new(false));
        let mut state = State {
            channels: 1,
            frames: Arc::new(AtomicU64::new(0)),
            cancelled: cancelled.clone(),
            callback: Callback::PlayFloat(Box::new(|o| o.fill(0.75))),
        };
        let mut out = [1f32; 4];
        drop(Device { stop, cancelled });
        assert!(rx.try_recv().is_ok());
        unsafe {
            process_state(&mut state, out.as_mut_ptr().cast(), ptr::null(), 4);
        }
        assert_eq!(out, [0.; 4]);
        let called = Arc::new(AtomicBool::new(false));
        let record = called.clone();
        state.callback =
            Callback::CaptureFloat(Box::new(move |_| record.store(true, Ordering::Relaxed)));
        unsafe {
            process_state(&mut state, ptr::null_mut(), out.as_ptr().cast(), 4);
        }
        assert!(!called.load(Ordering::Relaxed));
    }
}
