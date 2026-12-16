#!/usr/bin/env python3
"""Verify, snapshot and publish a Linux release. Dry-run performs no network I/O."""
import argparse
from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path
import re
import shlex
import stat
import subprocess
import sys
import tempfile
import time
import uuid

HERE = Path(__file__).resolve().parent
APP = HERE.parent.parent
VERIFIER = APP / "tools/linux-release-verify/bin/Release/net10.0/LinuxReleaseVerify.dll"
REMOTE_SOURCE = HERE / "linux_release_remote.py"
CHANNEL = "https://api.pitcrewdrive.nl/api/update/linux-x64/signed-v1"
DOWNLOADS = "https://pit.pitcrewdrive.nl/downloads/"
FILES = {"READY": 128, "package.tar.gz": 1536 * 1024 * 1024, "metadata.json": 4096,
         "metadata.sig": 64, "channel-envelope.json": 8192, "public-key.spki.der": 1024}


class ReleaseError(Exception):
    pass


def bounded_file(path, limit):
    fd = os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK)
    source = os.fdopen(fd, "rb")
    st = os.fstat(fd)
    if not stat.S_ISREG(st.st_mode) or st.st_size > limit:
        source.close()
        raise ReleaseError("Expected a bounded regular file: " + str(path))
    return source


@contextmanager
def snapshot(directory):
    source = Path(directory)
    if source.is_symlink() or not source.is_dir():
        raise ReleaseError("Choose a real signed-output directory")
    with tempfile.TemporaryDirectory(prefix="pitcrew-linux-publish-") as temporary:
        destination = Path(temporary)
        for name, limit in FILES.items():
            with bounded_file(source / name, limit) as original, (destination / name).open("xb") as copied:
                before = os.fstat(original.fileno())
                remaining = limit + 1
                while remaining:
                    block = original.read(min(1024 * 1024, remaining))
                    if not block:
                        break
                    copied.write(block)
                    remaining -= len(block)
                after = os.fstat(original.fileno())
                if not remaining or (before.st_size, before.st_mtime_ns, before.st_ctime_ns) != (
                        after.st_size, after.st_mtime_ns, after.st_ctime_ns):
                    raise ReleaseError("Signed output changed while copying: " + name)
        yield destination


def verify(directory, public_key=None, fingerprint=None):
    if not VERIFIER.is_file():
        raise ReleaseError("Build the trusted verifier first: dotnet build tools/linux-release-verify -c Release")
    command = ["dotnet", str(VERIFIER), "bundle", str(directory)]
    if public_key:
        command.extend(["--public-key", str(Path(public_key).resolve()), "--fingerprint", fingerprint])
    result = subprocess.run(command, capture_output=True, text=True, timeout=7200)
    if result.returncode:
        raise ReleaseError("Release signature verification failed. " + result.stderr.strip())
    report = json.loads(result.stdout)
    if not isinstance(report, dict) or set(report) != {"version", "sha256", "size", "expires", "keyId"} or \
            not isinstance(report["version"], str) or not re.fullmatch(
            r"(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})", report["version"]):
        raise ReleaseError("Invalid verifier response")
    if any(not isinstance(report[key], str) or not re.fullmatch(r"[0-9a-f]{64}", report[key]) for key in ("sha256", "keyId")):
        raise ReleaseError("Invalid verifier digests")
    if type(report["size"]) is not int or not 0 < report["size"] <= FILES["package.tar.gz"] or \
            type(report["expires"]) is not int or report["expires"] <= time.time():
        raise ReleaseError("Invalid or expired verified release")
    return report


def artifact_files(directory, version):
    base = "PitCrew-" + version + "-linux-x64"
    names = {"package.tar.gz": base + ".tar.gz", "channel-envelope.json": base + ".envelope.json",
             "metadata.json": base + ".metadata.json", "metadata.sig": base + ".metadata.sig",
             "public-key.spki.der": base + ".public-key.spki.der"}
    result = []
    for source, name in names.items():
        path = directory / source
        with path.open("rb") as stream:
            digest = hashlib.file_digest(stream, "sha256").hexdigest()
        result.append({"source": str(path), "name": name, "sha256": digest, "size": path.stat().st_size})
    return result


def write_state(directory, value):
    path = directory / (".state-" + uuid.uuid4().hex)
    try:
        with path.open("x", encoding="utf-8") as output:
            os.chmod(path, 0o600)
            json.dump(value, output, separators=(",", ":"))
            output.flush()
            os.fsync(output.fileno())
        os.replace(path, directory / "state.json")
        fd = os.open(directory, os.O_DIRECTORY | os.O_RDONLY | os.O_NOFOLLOW)
        try:
            os.fsync(fd)
        finally:
            os.close(fd)
    finally:
        path.unlink(missing_ok=True)


def load_state(directory):
    directory = Path(directory)
    st = directory.lstat()
    if not stat.S_ISDIR(st.st_mode) or st.st_uid != os.getuid() or stat.S_IMODE(st.st_mode) & 0o077:
        raise ReleaseError("Rollback requires the original private state directory")
    with bounded_file(directory / "state.json", 3 * 1024 * 1024) as source:
        value = json.load(source)
    if value.get("schema") != 1 or value.get("status") not in (
            "prepared", "channel-changed", "complete", "rolled-back", "rollback-conflict", "rollback-failed"):
        raise ReleaseError("Invalid rollback state")
    for field in ("previous", "published"):
        item = value[field]
        if set(item) != {"exists", "hex"} or type(item["exists"]) is not bool or \
                (item["hex"] is not None and (not isinstance(item["hex"], str) or
                 len(item["hex"]) > 2 * 1024 * 1024 or not re.fullmatch(r"(?:[0-9a-f]{2})*", item["hex"]))) or \
                (not item["exists"] and item["hex"] is not None):
            raise ReleaseError("Invalid rollback channel state")
    return directory, value


class Remote:
    def __init__(self, host, root=None, sudo=False):
        self.host, self.root, self.sudo = host, root, sudo
        self.code = REMOTE_SOURCE.read_text(encoding="utf-8")

    def _command(self, operation, *arguments):
        remote = (["sudo", "-n"] if self.sudo else []) + ["python3", "-c", self.code, operation, *arguments]
        return ["ssh", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10", self.host, shlex.join(remote)]

    def request(self, operation, value):
        result = subprocess.run(self._command(operation), input=json.dumps(value).encode(), capture_output=True, timeout=90)
        if result.returncode:
            raise ReleaseError("Remote " + operation + " failed on " + self.host)
        return json.loads(result.stdout)

    def publish(self, files):
        stage = ".pitcrew-linux-" + uuid.uuid4().hex
        request = {"root": self.root, "stage": stage}
        self.request("begin", request)
        try:
            for item in files:
                command = self._command("upload", self.root, stage, item["name"], item["sha256"], str(item["size"]))
                with open(item["source"], "rb") as source:
                    result = subprocess.run(command, stdin=source, capture_output=True, timeout=7200)
                if result.returncode:
                    raise ReleaseError("Remote upload failed on " + self.host)
            self.request("commit", {**request, "files": [{k: v for k, v in item.items() if k != "source"} for item in files]})
        finally:
            self.request("cleanup", request)

    def current(self):
        return self.request("channel-get", {})

    def compare_and_set(self, old, new):
        return self.request("channel-cas", {"old": old, "new": new})["changed"]


def check_downloads(files):
    # Curl writes into a private file; response bodies have explicit size limits.
    for item in files:
        with tempfile.NamedTemporaryFile(prefix="pitcrew-download-check-") as output:
            result = subprocess.run(["curl", "--fail", "--silent", "--show-error", "--max-time", "7200",
                                     "--max-filesize", str(item["size"]), "--proto", "=https", "--output", output.name,
                                     "--write-out", "%{http_code}", DOWNLOADS + item["name"]],
                                    capture_output=True, timeout=7210)
            with open(output.name, "rb") as stream:
                digest = hashlib.file_digest(stream, "sha256").hexdigest()
            if result.returncode or result.stdout != b"200" or os.fstat(output.fileno()).st_size != item["size"] or digest != item["sha256"]:
                raise ReleaseError("Public download verification failed for " + item["name"])


def check_channel(expected):
    result = subprocess.run(["curl", "--fail", "--silent", "--show-error", "--max-time", "30",
                             "--max-filesize", "8192", "--proto", "=https", "--write-out", "\\n%{http_code}", CHANNEL],
                            capture_output=True, timeout=40)
    if result.returncode or result.stdout != expected + b"\n200":
        raise ReleaseError("Public signed channel differs from the verified envelope")


def restore(remote, directory, state):
    if state["status"] == "rolled-back":
        return
    try:
        changed = remote.compare_and_set(state["published"], state["previous"])
    except (Exception, KeyboardInterrupt):
        state["status"] = "rollback-failed"
        write_state(directory, state)
        raise ReleaseError("Rollback could not be confirmed; retain " + str(directory))
    state["status"] = "rolled-back" if changed else "rollback-conflict"
    write_state(directory, state)
    if not changed:
        raise ReleaseError("Rollback refused: the channel changed since this release; retain " + str(directory))


def run(args, verifier=verify, matrix=None, pi=None, download_check=check_downloads, channel_check=check_channel):
    if args.rollback:
        if args.signed_output or args.apply or args.state_dir or args.public_key or args.fingerprint:
            raise ReleaseError("--rollback accepts only its original state directory")
        directory, state = load_state(args.rollback)
        if state["status"] == "rolled-back":
            print("No action: this state already records a completed rollback.")
            return
        restore(matrix or Remote("dre0ne82@192.168.0.100"), directory, state)
        print("Previous channel restored. Immutable release files were retained.")
        return
    if not args.signed_output or bool(args.public_key) != bool(args.fingerprint):
        raise ReleaseError("Supply signed output, and supply public key and fingerprint together")
    if args.apply and (args.public_key or args.fingerprint):
        raise ReleaseError("--apply requires the product's pinned key; explicit test/first-install keys are dry-run only")
    if bool(args.apply) != bool(args.state_dir):
        raise ReleaseError("--apply requires a new --state-dir; dry-run does not create persistent state")
    with snapshot(args.signed_output) as copied:
        report = verifier(copied, args.public_key, args.fingerprint)
        files = artifact_files(copied, report["version"])
        print("Verified version {version}, {size} bytes, sha256 {sha256}, key {keyId}, expires {expires}.".format(**report))
        if not args.apply:
            print("Dry run: no network used. Would publish package, immutable verification files and signed channel.")
            return
        directory = Path(args.state_dir).resolve()
        directory.mkdir(mode=0o700)  # exclusive: do not reuse another publication's state
        matrix = matrix or Remote("dre0ne82@192.168.0.100", "~/.www/html/pitcrew/downloads")
        pi = pi or Remote("dre0ne82@192.168.0.2", "/mnt/usb-media/pitcrew-backup/daily/website/downloads", sudo=True)
        previous = matrix.current()
        expected = (copied / "channel-envelope.json").read_bytes()
        if previous == {"exists": True, "hex": expected.hex()}:
            directory.rmdir()
            raise ReleaseError("Channel already contains this envelope; no files or channel changed")
        state = {"schema": 1, "status": "prepared", "version": report["version"], "previous": previous,
                 "published": {"exists": True, "hex": expected.hex()}}
        write_state(directory, state)  # durable backup before changing the channel
        matrix.publish(files)
        pi.publish(files)
        download_check(files)
        if verifier(copied, None, None) != report:
            raise ReleaseError("The verified release changed before publication")
        attempted = False
        try:
            attempted = True
            if not matrix.compare_and_set(previous, state["published"]):
                attempted = False
                raise ReleaseError("Channel changed concurrently; publication refused")
            state["status"] = "channel-changed"
            write_state(directory, state)
            channel_check(expected)
            state["status"] = "complete"
            write_state(directory, state)
        except (Exception, KeyboardInterrupt) as error:
            if attempted:
                try:
                    restore(matrix, directory, state)
                except ReleaseError as rollback_error:
                    raise ReleaseError(str(error) + "; " + str(rollback_error)) from error
            if isinstance(error, KeyboardInterrupt):
                raise ReleaseError("Interrupted; channel restored. Retain " + str(directory)) from error
            raise
        print("Release and signed channel verified. Rollback: --rollback " + shlex.quote(str(directory)))
        print("Pi download files synchronized; signed-v1 during failover remains maintenance-only.")


def parser():
    result = argparse.ArgumentParser(description=__doc__)
    result.add_argument("signed_output", nargs="?")
    result.add_argument("--apply", action="store_true")
    result.add_argument("--state-dir")
    result.add_argument("--rollback", metavar="STATE_DIR")
    result.add_argument("--public-key", help="Independently obtained DER key; dry-run only")
    result.add_argument("--fingerprint", help="Independently confirmed SHA-256 of DER key; dry-run only")
    return result


if __name__ == "__main__":
    try:
        run(parser().parse_args())
    except KeyboardInterrupt:
        print("Linux release publication interrupted. Retain the state directory; --rollback restores only the matching published channel.", file=sys.stderr)
        raise SystemExit(130)
    except (ReleaseError, OSError, ValueError, KeyError, subprocess.SubprocessError) as error:
        print("Linux release publication failed: " + str(error), file=sys.stderr)
        raise SystemExit(1)
