use super::super::Snapshot;
use super::{dashboard, texture, Options};
use std::io::{self, Read, Write};
use std::path::PathBuf;
use std::process::{Child, Command, Stdio};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::{Duration, Instant};

const MAGIC: u32 = 0x56524350;
#[derive(Debug)]
struct NativeError {
    code: i32,
    message: String,
}
impl std::fmt::Display for NativeError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(&self.message)
    }
}
impl std::error::Error for NativeError {}
fn native_error(err: &io::Error) -> Option<&NativeError> {
    err.get_ref()?.downcast_ref::<NativeError>()
}

fn invalid() -> io::Error {
    io::Error::other("Invalid SteamVR host reply")
}
fn request<W: Write, R: Read>(
    out: &mut W,
    input: &mut R,
    sequence: u64,
    command: u32,
    payload: &[u8],
) -> io::Result<Vec<u8>> {
    let mut packet = Vec::with_capacity(24 + payload.len());
    for v in [MAGIC, 3, command, payload.len() as u32] {
        packet.extend(v.to_le_bytes());
    }
    packet.extend(sequence.to_le_bytes());
    packet.extend(payload);
    out.write_all(&packet)?;
    out.flush()?;
    let mut header = [0; 24];
    input.read_exact(&mut header)?;
    let word = |i: usize| u32::from_le_bytes(header[i..i + 4].try_into().unwrap());
    let size = word(12) as usize;
    if word(0) != MAGIC
        || word(4) != 3
        || word(8) != command | 0x80000000
        || header[16..24] != sequence.to_le_bytes()
        || !(12..=128 * 1024).contains(&size)
    {
        return Err(invalid());
    }
    let mut body = vec![0; size];
    input.read_exact(&mut body)?;
    let n = u32::from_le_bytes(body[8..12].try_into().unwrap()) as usize;
    if n > size - 12 {
        return Err(invalid());
    }
    if body[..4] != [0; 4] {
        return Err(io::Error::other(NativeError {
            code: i32::from_le_bytes(body[..4].try_into().unwrap()),
            message: String::from_utf8_lossy(&body[12..12 + n]).into_owned(),
        }));
    }
    Ok(body.split_off(12 + n))
}
fn options(o: &Options) -> Vec<u8> {
    let mut data = Vec::with_capacity(24);
    for v in [o.width, o.distance, o.height, o.alpha, o.dashboard_width] {
        data.extend(v.to_le_bytes());
    }
    data.extend((2 | u32::from(o.world) | (u32::from(o.dashboard) << 2)).to_le_bytes());
    data
}
fn helper() -> io::Result<PathBuf> {
    let name = if cfg!(windows) {
        "pitcrew-vr-host.exe"
    } else {
        "pitcrew-vr-host"
    };
    let exe = std::env::current_exe()?;
    let direct = exe.parent().unwrap().join("vr").join(name);
    if direct.is_file() {
        return Ok(direct);
    }
    if cfg!(debug_assertions) {
        if let Some(dir) = option_env!("PITCREW_VR_BUILD_DIR") {
            let built = PathBuf::from(dir).join(name);
            if built.is_file() {
                return Ok(built);
            }
        }
    }
    Err(io::Error::new(
        io::ErrorKind::NotFound,
        direct.display().to_string(),
    ))
}
fn lock<T>(m: &Mutex<T>) -> std::sync::MutexGuard<'_, T> {
    m.lock().unwrap_or_else(std::sync::PoisonError::into_inner)
}
struct Input {
    options: Options,
    newest: Option<Snapshot>,
    recenter: bool,
    dashboard: dashboard::Mail,
}
fn pump(
    latest: &Mutex<Input>,
    done: &AtomicBool,
    ready: &AtomicBool,
    interval: Duration,
    mut call: impl FnMut(u32, &[u8]) -> io::Result<Vec<u8>>,
) -> io::Result<()> {
    let mut current = lock(&latest).options.clone();
    let mut generation = lock(latest).dashboard.generation;
    let mut params = generation.to_le_bytes().to_vec();
    params.extend(self::options(&current));
    call(1, &params)?;
    ready.store(true, Ordering::Release);
    while !done.load(Ordering::Acquire) {
        let (next, center, s, new_generation, frame, keys) = {
            let mut l = lock(&latest);
            (
                l.options.clone(),
                std::mem::take(&mut l.recenter),
                l.newest.take(),
                l.dashboard.generation,
                l.dashboard.frame.take(),
                std::mem::take(&mut l.dashboard.keys),
            )
        };
        if new_generation != generation {
            let reply = call(4, &new_generation.to_le_bytes())?;
            if reply != new_generation.to_le_bytes() {
                return Err(invalid());
            }
            generation = new_generation;
        }
        if next != current {
            call(2, &self::options(&next))?;
            current = next;
        }
        if center {
            call(3, &[])?;
        }
        if let Some(s) = s {
            let mut data = generation.to_le_bytes().to_vec();
            data.extend(texture::WIDTH.to_le_bytes());
            data.extend(texture::height(&s).to_le_bytes());
            data.extend(texture::render(&s, current.mini));
            call(5, &data)?;
        }
        if current.dashboard {
            if let Some(frame) = frame {
                if let Err(e) = call(6, &frame) {
                    if !matches!(native_error(&e).map(|e| e.code), Some(-107 | -108)) {
                        return Err(e);
                    }
                }
            }
            for key in keys {
                if key.generation == generation {
                    let (cmd, body) = key.packet();
                    if let Err(e) = call(cmd, &body) {
                        if native_error(&e).is_none() {
                            return Err(e);
                        }
                        if key.show {
                            lock(latest).dashboard.dismiss(generation, key.request);
                        }
                    }
                }
            }
        }
        let (flags, events) = dashboard::poll(&call(7, &[])?)?;
        lock(latest).dashboard.receive(generation, flags, events);
        if flags & 8 != 0 {
            return Ok(());
        }
        thread::sleep(interval);
    }
    let _ = call(9, &[]);
    Ok(())
}
pub struct Host {
    input: Arc<Mutex<Input>>,
    cancel: Arc<AtomicBool>,
    child: Arc<Mutex<Child>>,
    worker: Option<thread::JoinHandle<io::Result<()>>>,
    pub connected: Arc<AtomicBool>,
}
impl Host {
    pub fn spawn(options: &Options) -> io::Result<Self> {
        let path = helper()?;
        let mut cmd = Command::new(path);
        cmd.arg("--stdio")
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::null());
        #[cfg(windows)]
        {
            use std::os::windows::process::CommandExt;
            cmd.creation_flags(0x08000000);
        }
        let mut child = cmd.spawn()?;
        let mut out = child.stdin.take().unwrap();
        let mut reader = child.stdout.take().unwrap();
        let process = Arc::new(Mutex::new(child));
        let input = Arc::new(Mutex::new(Input {
            options: options.clone(),
            newest: None,
            recenter: false,
            dashboard: Default::default(),
        }));
        let cancel = Arc::new(AtomicBool::new(false));
        let connected = Arc::new(AtomicBool::new(false));
        let (latest, done, ready) = (input.clone(), cancel.clone(), connected.clone());
        let child = process.clone();
        let worker = thread::spawn(move || {
            // A stopped compositor may leave a native call or a pipe blocked. Only kill the child created above.
            let deadline = Arc::new(Mutex::new(None::<Instant>));
            let monitor_deadline = deadline.clone();
            let finished = Arc::new(AtomicBool::new(false));
            let ended = finished.clone();
            let stop = done.clone();
            let guard = thread::spawn(move || {
                let mut stop_deadline = None;
                while !ended.load(Ordering::Acquire) {
                    if stop.load(Ordering::Acquire) {
                        stop_deadline
                            .get_or_insert_with(|| Instant::now() + Duration::from_millis(400));
                    }
                    if stop_deadline.is_some_and(|end| Instant::now() >= end)
                        || lock(&monitor_deadline).is_some_and(|end| Instant::now() >= end)
                    {
                        let _ = lock(&child).kill();
                        break;
                    }
                    thread::sleep(Duration::from_millis(50));
                }
            });
            let mut seq = 0;
            let mut call = |cmd, bytes: &[u8]| {
                seq += 1;
                *lock(&deadline) = Some(Instant::now() + Duration::from_secs(5));
                let reply = request(&mut out, &mut reader, seq, cmd, bytes);
                *lock(&deadline) = None;
                reply
            };
            let result = pump(
                &latest,
                &done,
                &ready,
                Duration::from_millis(100),
                &mut call,
            );
            ready.store(false, Ordering::Release);
            finished.store(true, Ordering::Release);
            let _ = guard.join();
            result
        });
        Ok(Self {
            input,
            cancel,
            child: process,
            worker: Some(worker),
            connected,
        })
    }
    pub fn update(&self, s: &Snapshot, options: &Options, recenter: bool) {
        let mut input = lock(&self.input);
        input.newest = Some(s.clone());
        input.options = options.clone();
        input.recenter |= recenter;
    }
    pub fn panel<R>(&self, f: impl FnOnce(&mut dashboard::Mail) -> R) -> R {
        f(&mut lock(&self.input).dashboard)
    }
    pub fn outcome(&mut self) -> Option<io::Result<()>> {
        if self.worker.as_ref().is_some_and(|w| w.is_finished()) {
            return Some(
                self.worker
                    .take()
                    .unwrap()
                    .join()
                    .unwrap_or_else(|_| Err(invalid())),
            );
        }
        None
    }
}
impl Drop for Host {
    fn drop(&mut self) {
        self.cancel.store(true, Ordering::Release);
        if let Some(w) = self.worker.take() {
            let _ = w.join();
        }
        let mut child = lock(&self.child);
        let _ = child.kill();
        let _ = child.wait();
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn reply(command: u32, sequence: u64) -> Vec<u8> {
        let mut v = vec![];
        for n in [MAGIC, 3, command | 0x80000000, 12] {
            v.extend(n.to_le_bytes());
        }
        v.extend(sequence.to_le_bytes());
        v.extend([0; 12]);
        v
    }
    #[test]
    fn compositor_receives_geometry_recenter_and_only_the_latest_hud_frame_then_stops() {
        let options = Options::default();
        let latest = Mutex::new(Input {
            options,
            newest: Some(Snapshot::default()),
            recenter: false,
            dashboard: Default::default(),
        });
        let done = AtomicBool::new(false);
        let ready = AtomicBool::new(false);
        let mut commands = Vec::new();
        pump(&latest, &done, &ready, Duration::ZERO, |cmd, payload| {
            commands.push(cmd);
            match cmd {
                1 => {
                    assert_eq!(payload.len(), 32);
                    let mut next = lock(&latest);
                    next.options.distance = 3.;
                    next.recenter = true;
                }
                2 => assert_eq!(&payload[4..8], &3f32.to_le_bytes()),
                5 => assert_eq!(
                    payload.len(),
                    16 + (texture::WIDTH * texture::HEIGHT * 4) as usize
                ),
                7 => {
                    done.store(true, Ordering::Release);
                    return Ok(vec![1, 0, 0, 0, 0, 0, 0, 0]);
                }
                _ => {}
            }
            Ok(Vec::new())
        })
        .unwrap();
        assert_eq!(commands, [1, 2, 3, 5, 7, 9]);
        assert!(ready.load(Ordering::Acquire));
    }
    #[test]
    fn dashboard_generation_frame_and_keyboard_use_the_real_command_order() {
        let state = Mutex::new(Input {
            options: Options::default(),
            newest: None,
            recenter: false,
            dashboard: Default::default(),
        });
        let done = AtomicBool::new(false);
        let ready = AtomicBool::new(false);
        let mut commands = Vec::new();
        pump(&state, &done, &ready, Duration::ZERO, |cmd, payload| {
            commands.push(cmd);
            match cmd {
                1 => {
                    let mut input = lock(&state);
                    input.dashboard.clear();
                    let mut bytes = 2i64.to_le_bytes().to_vec();
                    bytes.extend(1u32.to_le_bytes());
                    bytes.extend(1u32.to_le_bytes());
                    bytes.extend([9, 8, 7, 255]);
                    input.dashboard.frame = Some(bytes);
                    for show in [true, false] {
                        input.dashboard.keys.push_back(dashboard::Keyboard {
                            show,
                            generation: 2,
                            request: 12,
                            masked: false,
                        });
                    }
                }
                4 => return Ok(payload.to_vec()),
                6 => {
                    assert_eq!(payload.len(), 20);
                    assert_eq!(&payload[16..], &[9, 8, 7, 255]);
                }
                8 | 10 => {
                    assert_eq!(&payload[0..8], &2i64.to_le_bytes());
                    assert_eq!(&payload[8..16], &12i64.to_le_bytes());
                }
                7 => {
                    done.store(true, Ordering::Release);
                    return Ok(vec![7, 0, 0, 0, 0, 0, 0, 0]);
                }
                _ => {}
            }
            Ok(Vec::new())
        })
        .unwrap();
        assert_eq!(commands, [1, 4, 6, 8, 10, 7, 9]);
        assert!(lock(&state).dashboard.shown);
    }

    #[test]
    fn matches_the_native_v3_header_and_rejects_another_sequence() {
        let o = self::options(&Options::default());
        let mut sink = Vec::new();
        assert_eq!(o.len(), 24);
        let mut good = io::Cursor::new(reply(2, 7));
        assert!(request(&mut sink, &mut good, 7, 2, &o).is_ok());
        assert_eq!(&sink[24..], &o);
        assert_eq!(&sink[16..24], &7u64.to_le_bytes());
        assert!(request(&mut vec![], &mut io::Cursor::new(reply(7, 6)), 7, 7, &[]).is_err());
    }
}
