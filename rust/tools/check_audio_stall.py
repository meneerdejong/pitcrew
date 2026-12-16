"""Linux end-to-end regression for the AMS2 lap-one recording stall.

Run with a debug build, bwrap and Xvfb. The entire replay runs in a private
PID/network namespace with a disposable profile, X display, audio config and
/dev/shm. No game installation, recording, microphone or user login is needed.
"""

import argparse
import contextlib
import math
import os
from pathlib import Path
import shutil
import sqlite3
import struct
import subprocess
import sys
import time

# v14 shared-memory offsets are from pitcrew-core/src/shared_memory/ams2.rs.
LAP_SECONDS = 20
HZ = 10
STEPS = 1070


def frame(step):
    data = bytearray(20704)

    def ints(at, *values):
        struct.pack_into("<" + "i" * len(values), data, at, *values)

    def floats(at, *values):
        struct.pack_into("<" + "f" * len(values), data, at, *values)

    t = step / HZ
    lap, elapsed = divmod(t, LAP_SECONDS)
    lap = int(lap)
    distance = 45 * elapsed
    best = LAP_SECONDS if lap else 0
    ints(0, 14, 1502, 2, 1, 2, 0, 1)
    ints(28, 1)
    for offset, text in [(29, b"Test driver"), (6444, b"GT3 Test"), (6508, b"GT3"),
                         (6576, b"Test circuit"), (6640, b"GP"),
                         (11056, b"GT3 Test"), (15152, b"GT3")]:
        data[offset:offset + len(text)] = text
    # A circular 900 m track. Pick a distance and speed consistent with the lap clock.
    angle = 2 * math.pi * elapsed / LAP_SECONDS
    radius = 900 / (2 * math.pi)
    floats(96, 400 + radius * math.cos(angle), 0, 300 + radius * math.sin(angle), distance)
    ints(112, 1, lap, lap + 1, int(elapsed * 3 / LAP_SECONDS) + 1)
    floats(6428, 0.8, 0, 0, 0)
    ints(6572, 20)
    floats(6704, 900)
    ints(6708, 3)
    floats(6716, best, best, elapsed)
    ints(6816, 1)
    floats(6820, 90, 450, 89, 180, 380, (28 - 0.1 * t) / 64, 64, 45, 7420, 9000)
    ints(6876, 5, 6)
    floats(6920, 0, 0, -45)
    floats(7072, 84, 85, 83, 85)
    floats(7184, 345, 322, 245, 216)
    ints(7320, 2 * step + 2)
    floats(7372, 186, 182, 190, 184)
    for offset in (7408 + 6 * 256, 7408 + 7 * 256):
        floats(offset, best)
    ints(9520, 2)
    floats(10800, 45)
    floats(20584, 88, 79, 93, 86, 85, 83, 91, 88, 79, 89, 86, 92)
    floats(20636, 5.1, 5.2, 6.6, 6.5)
    ints(20660, 3, 4)
    return data


@contextlib.contextmanager
def process(args, **kw):
    child = subprocess.Popen(args, **kw)
    try:
        yield child
    finally:
        if child.poll() is None:
            child.terminate()
            try:
                child.wait(3)
            except subprocess.TimeoutExpired:
                child.kill()
                child.wait(3)


def replay(db, config, app, recover):
    stub = Path("/tmp/AMS2AVX.exe")
    stub.write_text("#!/usr/bin/python3\nimport time\ntime.sleep(130)\n")
    stub.chmod(0o700)
    temp = Path("/dev/shm/frame")
    held = None
    with process([stub]):
        start = time.monotonic()
        for step in range(STEPS):
            if app.poll() is not None:
                raise RuntimeError("The desktop exited during recording")
            if step == 175:
                # The next five-second retry blocks in ALSA on the first new lap.
                config.unlink()
                os.mkfifo(config, 0o600)
            if step == 280:
                # Non-blocking open proves the driver really is waiting on this FIFO.
                # Keep the writer open without data, including at the end of the game.
                held = os.open(config, os.O_WRONLY | os.O_NONBLOCK)
                print("Audio open is blocked", flush=True)
            if step == 320 and recover:
                # A second pipe proves the worker makes another open attempt.
                config.unlink()
                os.mkfifo(config, 0o600)
                os.close(held)
                held = None
            if step == 440 and recover:
                held = os.open(config, os.O_WRONLY | os.O_NONBLOCK)
                print("Audio open retried after release", flush=True)
                config.unlink()
                config.symlink_to("/usr/share/alsa/alsa.conf")
                os.close(held)
                held = None
            temp.write_bytes(frame(step))
            temp.replace("/dev/shm/$pcars2$")
            if step in (315, 520, 910):
                count = db.execute("SELECT COUNT(*) FROM telemetry").fetchone()[0]
                print(f"Frame {step}, {count} saved", flush=True)
                if count < step - 40:
                    raise RuntimeError(f"Telemetry fell behind at sample {count}")
            time.sleep(max(0, start + (step + 1) / HZ - time.monotonic()))
    for _ in range(80):
        if db.execute("SELECT COUNT(*) FROM sessions WHERE ended_at IS NOT NULL").fetchone()[0]:
            break
        time.sleep(0.1)
    counts = tuple(db.execute("SELECT COUNT(*) FROM " + table).fetchone()[0]
                   for table in ("telemetry", "lap_times", "sessions", "sessions WHERE ended_at IS NOT NULL"))
    if held is not None:
        os.close(held)
    print("Samples, laps, sessions, closed sessions", counts)
    if counts[0] < STEPS - 40 or counts[1:] != (5, 1, 1):
        raise RuntimeError("Incomplete recording")


def isolated(recover):
    profile = Path("/tmp/data/pitcrew-rust")
    profile.mkdir(parents=True)
    (profile / "language").write_text("nl")
    for d in ("home", "runtime", "config", "cache"):
        Path("/tmp", d).mkdir(mode=0o700)
    Path("/tmp/.X11-unix").mkdir(mode=0o1777)
    os.environ.update(HOME="/tmp/home", XDG_DATA_HOME="/tmp/data", XDG_CONFIG_HOME="/tmp/config",
                      XDG_CACHE_HOME="/tmp/cache", XDG_RUNTIME_DIR="/tmp/runtime",
                      LIBGL_ALWAYS_SOFTWARE="1", LP_NUM_THREADS="2", WINIT_UNIX_BACKEND="x11",
                      PITCREW_OFFLINE="1", PULSE_SERVER="unix:/tmp/no-pulse",
                      __EGL_VENDOR_LIBRARY_FILENAMES="/usr/share/glvnd/egl_vendor.d/50_mesa.json",
                      __GLX_VENDOR_LIBRARY_NAME="mesa")
    app = ["/tmp/build/pitcrew-rust"]
    with process(["/tmp/Xvfb", "-displayfd", "1", "-screen", "0", "1280x780x24",
                  "-nolisten", "tcp"], stdout=subprocess.PIPE) as x, open("/tmp/app.log", "wb") as log:
        os.environ["DISPLAY"] = ":" + x.stdout.readline().decode().strip()
        with process(app, stdout=log, stderr=log):
            time.sleep(3)
        path = next(profile.rglob("telemetry.db"))
        with contextlib.closing(sqlite3.connect(path)) as db:
            db.executemany("INSERT OR REPLACE INTO coach_settings(setting_key,setting_value) VALUES(?,?)",
                           [("ui_countdown", "beeps"), ("ui_brake_trainer", "true"), ("ui_game", "AMS2")])
            db.commit()
            config = Path("/tmp/test-alsa.conf")
            config.symlink_to("/usr/share/alsa/alsa.conf")
            os.environ["ALSA_CONFIG_PATH"] = str(config)
            with process(app, stdout=log, stderr=log) as pc:
                time.sleep(2)
                replay(db, config, pc, recover)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--xvfb", type=Path, default=shutil.which("Xvfb"))
    parser.add_argument("--build", type=Path, default=Path(__file__).resolve().parents[1] / "target/debug")
    parser.add_argument("--recover", action="store_true", help="release ALSA during lap two and verify the retry")
    args = parser.parse_args()
    if sys.platform != "linux" or not args.xvfb or not shutil.which("bwrap"):
        parser.error("Linux, bwrap and Xvfb are required")
    # Keep the installed desktop and the real /dev/shm out of the replay.
    return subprocess.call([
        "bwrap", "--die-with-parent", "--unshare-net", "--unshare-pid", "--clearenv",
        "--setenv", "PATH", "/usr/bin:/bin", "--ro-bind", "/", "/", "--proc", "/proc",
        "--dev", "/dev", "--tmpfs", "/dev/shm", "--tmpfs", "/run", "--tmpfs", "/tmp",
        "--tmpfs", "/home", "--ro-bind", args.build.resolve(), "/tmp/build",
        "--ro-bind", args.xvfb.resolve(), "/tmp/Xvfb",
        "--ro-bind", Path(__file__).resolve(), "/tmp/check.py", "--chdir", "/tmp",
        "timeout", "145s", "/usr/bin/python3", "-u", "-c",
        "import check; check.isolated(" + repr(args.recover) + ")",
    ])


if __name__ == "__main__":
    sys.exit(main())
