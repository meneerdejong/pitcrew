# Native Linux audio and input regression

This console test must run on Linux with SDL2 2.0.14 or newer, a real PulseAudio
server (or PipeWire's PulseAudio compatibility service), libX11 and an Xvfb display
with `xdotool`. The test rejects SDL's dummy/disk audio drivers. It uses native SDL
virtual joystick injection for a reproducible wheel; physical wheel access uses
SDL's evdev backend and the desktop user's normal device permissions.

Provide a null sink and a remapped source from that sink's monitor, then set
`PULSE_SINK`, `PULSE_SOURCE`, `SDL_AUDIODRIVER=pulseaudio` and `DISPLAY`. The source
must carry the output tone: receiving empty microphone buffers is a test failure.
Generate a short real MP3 fixture (for example with ffmpeg's sine source) and run:

```sh
dotnet run --project tools/linux-platform-test/LinuxPlatformTest -c Debug -- \
  --mp3 /evidence/tone.mp3 --evidence /evidence/platform
```

Checks cover device enumeration, PCM loopback frequency and amplitude, finite
playback, pause/resume, bounded stop, capture stop/reopen/dispose, restarting from
stop handlers, managed MP3 decoding and native playback, focused Wayland key
events/focus loss/modifiers, binding cancellation/timeout, real X11 global key
state, native wheel binding/press/release and disconnection. The captured PCM WAV
is saved with the log evidence.

Wayland global keyboard capture is deliberately not claimed: focused key events
come from the frontend, while wheel buttons remain available in the background.
X11 uses the server's global keymap. Neither mode installs a system-wide keyboard
hook or changes the user's input-group permissions.
