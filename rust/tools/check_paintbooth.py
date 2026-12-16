"""Opt-in Linux desktop regression for the built-in PaintBooth editor.

Run python3 tools/check_paintbooth.py after a debug build. Requires bubblewrap,
Xvfb with XTest, xwininfo, Python Pillow with XCB, Mesa and WebKitGTK 4.1.
Use --xvfb for an unpacked Xvfb binary. All clicks and window messages target
a private display. Only the demo is painted, with no user profile or game.
With --drive, record a five-lap AMS2 fixture during a simulated audio stall
while the restored paint stays open on a hidden tab.
"""

import argparse
from contextlib import contextmanager
import ctypes as ct
import os
from pathlib import Path
import re
import shutil
import subprocess as sp
import sys
import time


@contextmanager
def process(args, **options):
    child = sp.Popen(args, **options)
    try:
        yield child
    finally:
        if child.poll() is None:
            child.terminate()
            try:
                child.wait(3)
            except sp.TimeoutExpired:
                child.kill()
                child.wait(3)


class ClientMessage(ct.Structure):
    _fields_ = [
        ("type", ct.c_int), ("serial", ct.c_ulong), ("send_event", ct.c_int),
        ("display", ct.c_void_p), ("window", ct.c_ulong), ("message_type", ct.c_ulong),
        ("format", ct.c_int), ("data", ct.c_long * 5),
    ]


class Desktop:
    def __init__(self, app):
        self.app = app
        self.x = ct.CDLL("libX11.so.6")
        self.test = ct.CDLL("libXtst.so.6")
        self.x.XOpenDisplay.restype = ct.c_void_p
        self.x.XInternAtom.restype = ct.c_ulong
        self.display = ct.c_void_p(self.x.XOpenDisplay(os.environ["DISPLAY"].encode()))
        if not self.display:
            raise RuntimeError("Cannot connect to the private Xvfb display")

    def sync(self, delay=0.14):
        self.x.XFlush(self.display)
        time.sleep(delay)

    def click(self, x, y):
        self.test.XTestFakeMotionEvent(self.display, 0, x, y, 0)
        self.sync()
        for down in (1, 0):
            self.test.XTestFakeButtonEvent(self.display, 1, down, 0)
            self.sync()
        time.sleep(0.45)

    def window(self):
        tree = sp.check_output(["xwininfo", "-root", "-tree"], text=True, timeout=3)
        match = re.search(r'(0x[0-9a-f]+).*?PaintBooth', tree)
        if not match:
            raise RuntimeError("No PaintBooth window in X11 tree\n" + tree[:1400])
        return int(match[1], 16)

    def close_window(self, window):
        # A window-manager close request should dock this same GTK view again.
        message = ClientMessage(33, 0, 1, self.display, window,
                                self.x.XInternAtom(self.display, b"WM_PROTOCOLS", 0), 32)
        message.data[0] = self.x.XInternAtom(self.display, b"WM_DELETE_WINDOW", 0)
        event = (ct.c_long * 24)()  # XEvent union
        ct.memmove(event, ct.byref(message), ct.sizeof(message))
        if not self.x.XSendEvent(self.display, ct.c_ulong(window), 0, 0, ct.byref(event)):
            raise RuntimeError("WM_DELETE_WINDOW failed")
        self.sync()

    def wait(self, stage, color, width=1060, timeout=15):
        from PIL import ImageGrab

        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            if self.app.poll() is not None:
                raise RuntimeError(f"Desktop exited during {stage}")
            image = ImageGrab.grab(xdisplay=os.environ["DISPLAY"])
            bounds = image.getbbox()
            # Sample only the 3D viewport, excluding the palette, tabs and text.
            area = image.crop((325, 160, 870, 540)).convert("RGB")
            colors = area.getcolors(area.width * area.height)
            blue = sum(n for n, (r, g, b) in colors if b > 110 and b > r + 55 and b > g + 18)
            white = sum(n for n, rgb in colors if min(rgb) > 130)
            # WebKit briefly flashes a completely white viewport at startup.
            if blue > 15000:
                state = "blue"
            elif 35000 < white < 95000:
                state = "white"
            elif blue < 1000 and white < 10000:
                state = "hidden"
            else:
                state = "loading"
            report = f"{stage}  bounds={bounds}  blue={blue}  white={white}"
            if bounds and bounds[2] == width and state == color:
                print(report, flush=True)
                return
            time.sleep(0.35)
        raise RuntimeError(f"Expected {color} at width {width}. Last frame: {report}")

    def check(self):
        # Dutch desktop, 1280x780 at 1x, no window manager.
        time.sleep(3)
        self.click(25, 31)  # Dashboard
        self.click(591, 23)  # PaintBooth
        self.wait("Demo loaded", "white", timeout=40)
        window = self.window()
        self.click(47, 223)  # Blue swatch
        self.click(145, 508)  # Paint the whole car
        self.wait("Painted in editor", "blue", timeout=18)
        self.click(170, 94)  # Separate window
        self.wait("Detached", "blue", width=1160)
        if self.window() != window:
            raise RuntimeError("Detaching replaced the WebKit window")
        self.close_window(window)
        self.wait("Docked again", "blue")
        self.click(37, 25)
        self.wait("Other tab", "hidden")
        self.click(591, 23)
        self.wait("Back from other tab", "blue")
        self.click(69, 94)
        self.wait("Library", "hidden")
        self.click(54, 95)
        self.wait("Back from library", "blue")
        if self.window() != window:
            raise RuntimeError("Switching pages replaced the WebKit window")
        self.quit()

    def quit(self):
        # Close through PitCrew's own HUD, including its final autosave.
        self.click(1030, 697)
        if self.app.wait(timeout=12) != 0:
            raise RuntimeError("Closing the dashboard failed")


def isolated(drive):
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
    with process(["/tmp/Xvfb", "-displayfd", "1", "-screen", "0", "1280x780x24",
                  "-nolisten", "tcp"], stdout=sp.PIPE) as xvfb:
        number = xvfb.stdout.readline().decode().strip()
        if not number.isdigit():
            raise RuntimeError("Xvfb failed to open a private display")
        os.environ["DISPLAY"] = ":" + number
        with process(["/tmp/build/pitcrew-rust"]) as app:
            Desktop(app).check()
        if drive:
            import sqlite3
            from contextlib import closing
            from audio import replay

            database = next(profile.rglob("telemetry.db"))
            with closing(sqlite3.connect(database)) as db:
                db.executemany("INSERT OR REPLACE INTO coach_settings(setting_key,setting_value) VALUES(?,?)",
                               [("ui_countdown", "beeps"), ("ui_brake_trainer", "true"), ("ui_game", "AMS2")])
                db.commit()
            config = Path("/tmp/test-alsa.conf")
            config.symlink_to("/usr/share/alsa/alsa.conf")
            os.environ["ALSA_CONFIG_PATH"] = str(config)
        with process(["/tmp/build/pitcrew-rust"]) as app:
            desktop = Desktop(app)
            time.sleep(3)
            desktop.click(25, 49 if drive else 31)  # Brake meter adds 18 pixels to the HUD.
            desktop.click(591, 23)
            desktop.wait("Restored from the isolated profile", "blue", timeout=40)
            if drive:
                window = desktop.window()
                desktop.click(37, 25)
                desktop.wait("Editor hidden before recording", "hidden")
                with closing(sqlite3.connect(database)) as db:
                    replay(db, config, app, recover=True)
                desktop.click(591, 23)
                desktop.wait("Back from the five-lap recording", "blue")
                if desktop.window() != window:
                    raise RuntimeError("The session replaced the editor")
            desktop.quit()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--xvfb", type=Path, default=shutil.which("Xvfb"))
    parser.add_argument("--build", type=Path, default=Path(__file__).resolve().parents[1] / "target/debug")
    parser.add_argument("--drive", action="store_true", help="record five laps with a hidden WebKit editor")
    args = parser.parse_args()
    if sys.platform != "linux" or not args.xvfb or not shutil.which("bwrap"):
        parser.error("Linux, bwrap and Xvfb are required")
    if not (args.build / "pitcrew-rust").is_file():
        parser.error("Build pitcrew-rust first or specify --build")
    return sp.call([
        "bwrap", "--die-with-parent", "--unshare-net", "--unshare-pid", "--unshare-ipc",
        "--clearenv", "--setenv", "PATH", "/usr/bin:/bin",
        "--ro-bind", "/usr", "/usr", "--ro-bind", "/etc", "/etc",
        "--symlink", "usr/bin", "/bin", "--symlink", "usr/lib", "/lib",
        "--symlink", "usr/lib64", "/lib64", "--proc", "/proc", "--dev", "/dev",
        "--tmpfs", "/dev/shm", "--tmpfs", "/run", "--tmpfs", "/tmp",
        "--ro-bind", args.build.resolve(), "/tmp/build",
        "--ro-bind", args.xvfb.resolve(), "/tmp/Xvfb",
        "--ro-bind", Path(__file__).resolve(), "/tmp/check.py", "--chdir", "/tmp",
        "--ro-bind", Path(__file__).resolve().with_name("check_audio_stall.py"), "/tmp/audio.py",
        "timeout", "310s" if args.drive else "180s", "/usr/bin/python3", "-u", "-c",
        "import check; check.isolated(" + repr(args.drive) + ")",
    ])


if __name__ == "__main__":
    sys.exit(main())
