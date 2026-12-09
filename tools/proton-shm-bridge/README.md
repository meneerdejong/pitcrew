# PitCrew Proton shared-memory bridge

This is PitCrew's own Win64 helper and Linux launcher. It opens the existing
Windows named mappings **inside the game's Wine/Proton prefix** and publishes
complete raw snapshots to `/dev/shm`, where the native Linux readers expect them.
It does not start a game, install a game plugin, change game files or create a
replacement Windows telemetry mapping.

| Group | Windows mappings | Linux files |
| --- | --- | --- |
| `ams2` | `$pcars2$` | `/dev/shm/$pcars2$` |
| `ac`, `acr` | `Local\acpmf_physics`, `Local\acpmf_graphics`, `Local\acpmf_static` | `/dev/shm/acpmf_*` |
| `acevo` | `Local\acevo_pmf_physics`, `Local\acevo_pmf_graphics`, `Local\acevo_pmf_static` | `/dev/shm/acevo_pmf_*` |
| `lmu` | `LMU_Data` | `/dev/shm/LMU_Data` |
| `rr` | `$R3E` | `/dev/shm/$R3E` |
| `all` | All entries above | All available mappings |

BeamNG, DiRT Rally and RBR's UDP integration do not need this helper.

## Run with the exact game prefix

Keep the native PitCrew Linux app open and start the game through Steam. In a
terminal in the same desktop/runtime context, run:

```sh
bash ./bridge/pitcrew-proton-bridge \
  --proton '/path/to/the-selected-Proton/proton' \
  --compat-data '/path/to/SteamLibrary/steamapps/compatdata/APPID' \
  --steam-root '/path/to/Steam' --group ams2
```

Choose the Proton build selected for that game in Steam. Compatibility data is
the directory **containing its existing `pfx`**. The launcher forwards the
canonical `STEAM_COMPAT_DATA_PATH`, `STEAM_COMPAT_CLIENT_INSTALL_PATH` and
`WINEPREFIX`. It refuses a conflicting inherited `WINEPREFIX`; it never creates
a second prefix as a fallback. Steam-provided compatibility-tool paths can be
used when `--proton` is omitted. The upstream runtime is
[Valve's Proton](https://github.com/ValveSoftware/Proton).

Only one publisher per Linux user can hold the launcher's `flock`. Private
ownership state is keyed on that same Linux user, so another game prefix can
recover proven stale files after a whole-process crash. A separate
Windows mutex also prevents duplicate helpers in one prefix. Ctrl+C stops this
helper. The launcher asks it to exit and invokes ownership-checked cleanup after
an unexpected exit. It does not run `wineserver -k` or stop another Wine program.

The package puts the launcher and `pitcrew-proton-bridge.exe` next to each other
in `bridge/`. From this source directory the launcher also finds `bin/`. The
fixture executable is for tests and must not be included in the desktop package.

## Snapshot and lifetime contract

Each iteration opens the mapping read-only, validates its committed readable
regions with `VirtualQuery` (maximum 64 MiB), makes two matching bounded copies
with `ReadProcessMemory`, then unmaps and closes its source handle. Releasing
the source every frame lets the helper detect that the game has closed its
mapping. The normal interval is 20 ms, configurable between 10 and 1000 ms.
LMU's existing waiters/busy map and event are used when present, with a 5 ms
bounded wait and the lock held only across copying. Other sources use the
stable-copy check. Filesystem writes happen after releasing the game lock.

The public file is replaced atomically from the same tmpfs. Private hardlinks in
`/dev/shm/.pitcrew-bridge-<owner>/` prove which inodes this helper owns, including
after a crash. An existing unowned public file is refused. Shutdown and recovery
delete only matching owned inodes; they preserve foreign files and symlinks.

Our opt-in heartbeat is `/dev/shm/.pitcrew-owned-heartbeat.<map-leaf>`. Its ASCII
protocol is four LF-terminated lines:

```text
PITCREW-BRIDGE-1
<64 lowercase hex owner key>
<raw snapshot last-write FILETIME as an unsigned decimal integer>
<raw snapshot byte length>
```

The matching marker is published before its raw snapshot. Linux readers retry a
brief mismatched pair; they reject invalid pairs and owned snapshots older than
five seconds. This stops frozen telemetry after helper SIGKILL. Third-party files
without this opt-in marker keep the established reader behavior. Heartbeats also
have private inode ownership proof, so cleanup preserves an unowned marker.

## Build and offline integration test

Use MinGW-w64's x86-64 C compiler on Linux; no .NET runtime is needed by the
Windows helper. The produced PE imports the standard Windows system/CRT APIs.
The build writes `runtime.sha256` for the C source, build script and PE together.
The Linux package script checks that record and compares the published PE to the
recorded input. Rebuild the helper whenever either source or build script changes;
the record is a consistency check, not a signature or proof of origin.

```sh
bash tools/proton-shm-bridge/build.sh
dotnet run --project tools/proton-shm-bridge/BridgeTest -c Debug -- \
  --wine /usr/lib/wine/wine64 --bin tools/proton-shm-bridge/bin \
  --evidence /artifacts/bridge
```

The Wine test uses its own prefix, an Xvfb display and a real Win32 producer. It
checks live Windows mapping updates through the production Linux AMS2 reader,
LMU's lock/event, producer close/recreation, truncation repair, SIGKILL expiry,
restart, owned cleanup and preservation of a foreign file. No game is launched.
The bounded Docker runner can run this suite independently with
`--bridge --suite bridge`; it records compiler/source hashes, logs and results.

Real Steam/Proton game verification remains separate: AMS2, RaceRoom, AC, AC Rally, AC EVO
and LMU must each be driven in their selected Proton build and Steam runtime.
The Wine fixture proves the named-memory transport and reader lifetime contract;
it does not establish every game's current telemetry layout or container/runtime
namespace behavior. The existing game reader checks remain required.

The Win32 APIs are documented by Microsoft:
[OpenFileMappingW](https://learn.microsoft.com/en-us/windows/win32/api/memoryapi/nf-memoryapi-openfilemappingw),
[VirtualQuery](https://learn.microsoft.com/en-us/windows/win32/api/memoryapi/nf-memoryapi-virtualquery),
and [MoveFileExW](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-movefileexw).
