#!/usr/bin/env python3
"""Copies PitCrew.Core and PitCrew.Services out of the repository and replaces, by text, the wall clock and the engine's
timers with VirtualClock (VirtualClock.cs), so the C# coaching engine can be replayed deterministically.

    python rewrite_clock.py <App folder> <destination folder>

The destination gets PitCrew.Core, PitCrew.Services, vendor/SIPSorcery and Directory.Build.props, with VirtualClock.cs in
the copy of PitCrew.Core and VirtualAudio.cs in the copy of PitCrew.Services, and substitutions.txt: every line that
changed, before and after (also written beside this script). Nothing else is changed; of the repository only that list is written.

What is replaced:
  everywhere (PitCrew.Core and PitCrew.Services):
    DateTime.Now, DateTime.UtcNow, DateTime.Today, DateTimeOffset.Now, DateTimeOffset.UtcNow  -> VirtualClock.*
    Environment.TickCount64, Environment.TickCount                                           -> VirtualClock.*
    Stopwatch (the type, System.Diagnostics.Stopwatch too)                                    -> VirtualStopwatch
    Environment.GetFolderPath(                     -> VirtualClock.GetFolderPath(   (sandbox: never the player's folders)
    AudioDevices.CreateOutput( / CreateInput(      -> VirtualAudio.NoAudioOutput( / NoAudioInput(  (no sound device)
  in the engine's own files (SCHEDULED, below) only:
    Task.Delay(  -> VirtualClock.Delay(      (continued with ContinueWith or awaited: runs when pumped)
    Task.Run(    -> VirtualClock.Run(        (runs at the next pump)

It stops with an error when an engine file still has a timer or a thread it does not know how to replace.
"""
import os
import re
import shutil
import sys

CLOCK = [
    (r"\bSystem\.DateTime\.UtcNow\b", "VirtualClock.UtcNow"),
    (r"\bSystem\.DateTime\.Now\b", "VirtualClock.Now"),
    (r"\bDateTime\.UtcNow\b", "VirtualClock.UtcNow"),
    (r"\bDateTime\.Now\b", "VirtualClock.Now"),
    (r"\bDateTime\.Today\b", "VirtualClock.Today"),
    (r"\bDateTimeOffset\.UtcNow\b", "VirtualClock.OffsetUtcNow"),
    (r"\bDateTimeOffset\.Now\b", "VirtualClock.OffsetNow"),
    (r"\bEnvironment\.TickCount64\b", "VirtualClock.TickCount64"),
    (r"\bEnvironment\.TickCount\b", "VirtualClock.TickCount"),
    (r"\bSystem\.Diagnostics\.Stopwatch\b", "VirtualStopwatch"),
    (r"(?<![\w.])Stopwatch\b", "VirtualStopwatch"),
]
SANDBOX = [
    (r"\bEnvironment\.GetFolderPath\(", "VirtualClock.GetFolderPath("),
    (r"\bAudioDevices\.CreateOutput\(", "VirtualAudio.NoAudioOutput("),
    (r"\bAudioDevices\.CreateInput\(", "VirtualAudio.NoAudioInput("),
]
SCHEDULE = [
    (r"\bTask\.Delay\(", "VirtualClock.Delay("),
    (r"\bTask\.Run\(", "VirtualClock.Run("),
]

# The engine and what it calls back into on its own timers (paths in PitCrew.Services).
SCHEDULED = re.compile(r"^(CoachingEngine(\.\w+)?\.cs|CornerCoachVoice\.cs)$")
# Not allowed to stay in a SCHEDULED file after the rewrite.
UNKNOWN_THREADING = re.compile(
    r"\bTask\.(Delay|Run|Factory|Yield|WhenAll|WhenAny)\b|\bnew\s+(System\.Threading\.)?Timer\b|\bPeriodicTimer\b"
    r"|\bThreadPool\.|\bnew\s+Thread\b|\bParallel\.|\bThread\.Sleep\b|\.ConfigureAwait\(")

SKIP_DIRS = {"bin", "obj"}


def copy_tree(src, dst):
    for root, dirs, files in os.walk(src):
        dirs[:] = [d for d in dirs if d not in SKIP_DIRS]
        rel = os.path.relpath(root, src)
        os.makedirs(os.path.join(dst, rel), exist_ok=True)
        for name in files:
            shutil.copy2(os.path.join(root, name), os.path.join(dst, rel, name))


def rewrite(path, rel, rules, log):
    with open(path, encoding="utf-8-sig", newline="") as f:
        text = f.read()
    bom = open(path, "rb").read(3) == b"\xef\xbb\xbf"
    lines = text.split("\n")
    changed = False
    for i, line in enumerate(lines):
        new = line
        for pattern, replacement in rules:
            new = re.sub(pattern, replacement, new)
        if new != line:
            log.append(f"{rel}:{i + 1}\n  - {line.strip()}\n  + {new.strip()}")
            lines[i] = new
            changed = True
    if changed:
        with open(path, "w", encoding="utf-8-sig" if bom else "utf-8", newline="") as f:
            f.write("\n".join(lines))
    return "\n".join(lines)


def main():
    if len(sys.argv) != 3:
        sys.exit(__doc__)
    app, dest = os.path.abspath(sys.argv[1]), os.path.abspath(sys.argv[2])
    if os.path.commonpath([app, dest]) == app:
        sys.exit("the destination must be outside the repository")
    here = os.path.dirname(os.path.abspath(__file__))
    if os.path.exists(dest):
        shutil.rmtree(dest)
    for part in ("PitCrew.Core", "PitCrew.Services", os.path.join("vendor", "SIPSorcery")):
        copy_tree(os.path.join(app, part), os.path.join(dest, part))
    shutil.copy2(os.path.join(app, "Directory.Build.props"), os.path.join(dest, "Directory.Build.props"))
    # A licence file the net10.0 build of PitCrew.Services copies to its output
    licence = os.path.join("tools", "linux-vr", "vendor", "OpenVR-LICENSE.txt")
    os.makedirs(os.path.dirname(os.path.join(dest, licence)), exist_ok=True)
    shutil.copy2(os.path.join(app, licence), os.path.join(dest, licence))
    shutil.copy2(os.path.join(here, "VirtualClock.cs"), os.path.join(dest, "PitCrew.Core", "VirtualClock.cs"))
    shutil.copy2(os.path.join(here, "VirtualAudio.cs"), os.path.join(dest, "PitCrew.Services", "VirtualAudio.cs"))

    log = []
    problems = []
    for project in ("PitCrew.Core", "PitCrew.Services"):
        base = os.path.join(dest, project)
        for root, dirs, files in os.walk(base):
            dirs[:] = sorted(d for d in dirs if d not in SKIP_DIRS)
            for name in sorted(files):
                if not name.endswith(".cs") or name in ("VirtualClock.cs", "VirtualAudio.cs"):
                    continue
                path = os.path.join(root, name)
                rel = os.path.relpath(path, dest).replace("\\", "/")
                scheduled = project == "PitCrew.Services" and root == base and SCHEDULED.match(name)
                rules = CLOCK + SANDBOX + (SCHEDULE if scheduled else [])
                text = rewrite(path, rel, rules, log)
                if scheduled:
                    for i, line in enumerate(text.split("\n")):
                        code = line.split("//")[0]
                        if UNKNOWN_THREADING.search(code):
                            problems.append(f"{rel}:{i + 1}: {line.strip()}")
                        if ".ContinueWith(" in code and "VirtualClock.Delay(" not in code:
                            problems.append(f"{rel}:{i + 1}: ContinueWith on something else: {line.strip()}")
    # Beside the copy, and beside this script (committed: what the C# reference changed, for anyone to read)
    for folder in (dest, here):
        with open(os.path.join(folder, "substitutions.txt"), "w", encoding="utf-8", newline="\n") as f:
            f.write(f"{len(log)} lines changed by rewrite_clock.py\n\n")
            f.write("\n".join(log) + "\n")
    if problems:
        sys.exit("not rewritten, stop:\n" + "\n".join(problems))
    print(f"{len(log)} lines changed; the list is in {os.path.join(dest, 'substitutions.txt')}")


if __name__ == "__main__":
    main()
