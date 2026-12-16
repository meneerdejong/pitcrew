"""Local publisher regressions: fake network/database, real private snapshots/files.

Cryptographic rejection is covered by linux-release-verify's integration tests;
this suite checks that a verifier rejection cannot reach a transport.
"""
import contextlib
import copy
import hashlib
import importlib.util
import io
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

HERE = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location("publisher", HERE / "publish_linux_release.py")
pub = importlib.util.module_from_spec(spec)
spec.loader.exec_module(pub)


class FakeRemote:
    def __init__(self, value=None, on_publish=None):
        self.value = copy.deepcopy(value or {"exists": False, "hex": None})
        self.on_publish = on_publish
        self.files = {}
        self.calls = []
        self.before_cas = None
        self.uncertain_once = False

    def current(self):
        self.calls.append("current")
        return copy.deepcopy(self.value)

    def publish(self, files):
        self.calls.append("publish")
        self.files = {item["name"]: Path(item["source"]).read_bytes() for item in files}
        if self.on_publish:
            self.on_publish()

    def compare_and_set(self, old, new):
        self.calls.append("cas")
        if self.before_cas:
            action, self.before_cas = self.before_cas, None
            action()
        if self.value != old:
            return False
        self.value = copy.deepcopy(new)
        if self.uncertain_once:
            self.uncertain_once = False
            raise OSError("SSH response lost after successful write")
        return True


class PublisherTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)
        self.bundle = self.root / "signed"
        self.bundle.mkdir()
        for name in pub.FILES:
            (self.bundle / name).write_bytes(("fixture:" + name).encode())
        self.state = self.root / "new-state"
        self.report = {"version": "0.8.9", "sha256": hashlib.sha256((self.bundle / "package.tar.gz").read_bytes()).hexdigest(),
                       "size": (self.bundle / "package.tar.gz").stat().st_size, "expires": 4102444800, "keyId": "a" * 64}
        self.matrix, self.pi = FakeRemote(), FakeRemote()

    def args(self, *extra):
        return pub.parser().parse_args([str(self.bundle), *extra])

    def verifier(self, directory, key=None, fingerprint=None):
        return self.report.copy()

    def run_publish(self, args=None, verifier=None, channel_check=None):
        with contextlib.redirect_stdout(io.StringIO()):
            pub.run(args or self.args("--apply", "--state-dir", str(self.state)), verifier=verifier or self.verifier,
                    matrix=self.matrix, pi=self.pi, download_check=lambda files: None,
                    channel_check=channel_check or (lambda expected: None))

    def test_verifier_rejection_has_no_network_or_state(self):
        def rejected(*args):
            raise pub.ReleaseError("invalid signature")
        with self.assertRaisesRegex(pub.ReleaseError, "invalid signature"):
            self.run_publish(verifier=rejected)
        self.assertEqual(self.matrix.calls + self.pi.calls, [])
        self.assertFalse(self.state.exists())

    def test_explicit_key_dry_run_has_no_network(self):
        seen = []
        def verify(directory, key, fingerprint):
            seen.append((key, fingerprint))
            return self.report
        self.run_publish(self.args("--public-key", "independent.der", "--fingerprint", "b" * 64), verifier=verify)
        self.assertEqual(seen, [("independent.der", "b" * 64)])
        self.assertEqual(self.matrix.calls + self.pi.calls, [])

    def test_apply_refuses_explicit_key_before_verification_or_network(self):
        with self.assertRaisesRegex(pub.ReleaseError, "pinned key"):
            self.run_publish(self.args("--apply", "--state-dir", str(self.state), "--public-key", "test.der", "--fingerprint", "b" * 64),
                             verifier=lambda *args: self.fail("must not verify an override for apply"))
        self.assertEqual(self.matrix.calls, [])

    def test_snapshot_survives_source_change_and_publishes_all_verification_files(self):
        original = (self.bundle / "package.tar.gz").read_bytes()
        self.matrix.on_publish = lambda: (self.bundle / "package.tar.gz").write_bytes(b"changed source")
        self.run_publish()
        name = "PitCrew-0.8.9-linux-x64.tar.gz"
        self.assertEqual(self.matrix.files[name], original)
        self.assertEqual(self.pi.files[name], original)
        self.assertEqual(len(self.pi.files), 5)
        state = json.loads((self.state / "state.json").read_text())
        self.assertEqual(state["status"], "complete")
        self.assertEqual(state["previous"], {"exists": False, "hex": None})
        self.assertEqual(self.state.stat().st_mode & 0o777, 0o700)
        self.assertEqual((self.state / "state.json").stat().st_mode & 0o777, 0o600)

    def test_backup_is_durable_before_first_upload(self):
        old = {"exists": True, "hex": b"old-public-envelope".hex()}
        self.matrix.value = old.copy()
        def inspect_backup():
            state = json.loads((self.state / "state.json").read_text())
            self.assertEqual(state["previous"], old)
            self.assertEqual(state["status"], "prepared")
        self.matrix.on_publish = inspect_backup
        self.run_publish()

    def test_bad_public_channel_restores_previous_or_absent_setting(self):
        for previous in ({"exists": False, "hex": None}, {"exists": True, "hex": ""}, {"exists": True, "hex": None}):
            with self.subTest(previous=previous):
                self.state = self.root / ("state-" + str(len(list(self.root.iterdir()))))
                self.matrix = FakeRemote(previous)
                def bad_channel(expected):
                    raise pub.ReleaseError("bad channel")
                with self.assertRaisesRegex(pub.ReleaseError, "bad channel"):
                    self.run_publish(channel_check=bad_channel)
                self.assertEqual(self.matrix.value, previous)
                self.assertEqual(json.loads((self.state / "state.json").read_text())["status"], "rolled-back")

    def test_lost_cas_response_attempts_safe_rollback(self):
        self.matrix.uncertain_once = True
        with self.assertRaisesRegex(OSError, "response lost"):
            self.run_publish()
        self.assertEqual(self.matrix.value, {"exists": False, "hex": None})
        self.assertEqual(self.matrix.calls.count("cas"), 2)

    def test_concurrent_channel_change_is_not_overwritten(self):
        newer = {"exists": True, "hex": b"another release".hex()}
        self.matrix.before_cas = lambda: setattr(self.matrix, "value", newer.copy())
        with self.assertRaisesRegex(pub.ReleaseError, "concurrently"):
            self.run_publish()
        self.assertEqual(self.matrix.value, newer)
        self.assertEqual(self.matrix.calls.count("cas"), 1)

    def test_rollback_does_not_replace_a_later_release(self):
        newer = {"exists": True, "hex": b"later release".hex()}
        def changed_channel(expected):
            self.matrix.value = newer.copy()
            raise pub.ReleaseError("channel differs")
        with self.assertRaisesRegex(pub.ReleaseError, "Rollback refused"):
            self.run_publish(channel_check=changed_channel)
        self.assertEqual(self.matrix.value, newer)
        self.assertEqual(json.loads((self.state / "state.json").read_text())["status"], "rollback-conflict")

    def test_explicit_rollback_and_repeat_preserve_release_files(self):
        self.run_publish()
        files = self.matrix.files.copy()
        self.run_publish(pub.parser().parse_args(["--rollback", str(self.state)]))
        self.assertEqual(self.matrix.value, {"exists": False, "hex": None})
        self.assertEqual(self.matrix.files, files)
        calls = self.matrix.calls.count("cas")
        self.run_publish(pub.parser().parse_args(["--rollback", str(self.state)]))
        self.assertEqual(self.matrix.calls.count("cas"), calls)

    def test_already_current_refuses_before_uploads(self):
        self.matrix.value = {"exists": True, "hex": (self.bundle / "channel-envelope.json").read_bytes().hex()}
        with self.assertRaisesRegex(pub.ReleaseError, "already contains"):
            self.run_publish()
        self.assertEqual(self.matrix.calls, ["current"])
        self.assertEqual(self.pi.calls, [])
        self.assertFalse(self.state.exists())

    def test_keyboard_interrupt_after_channel_write_rolls_back(self):
        def interrupted(expected):
            raise KeyboardInterrupt()
        with self.assertRaisesRegex(pub.ReleaseError, "channel restored"):
            self.run_publish(channel_check=interrupted)
        self.assertEqual(self.matrix.value, {"exists": False, "hex": None})
        self.assertEqual(json.loads((self.state / "state.json").read_text())["status"], "rolled-back")

    def test_existing_or_public_state_directory_is_refused(self):
        self.state.mkdir()
        with self.assertRaises(FileExistsError):
            self.run_publish()
        self.assertEqual(self.matrix.calls, [])
        self.state.chmod(0o755)
        with self.assertRaisesRegex(pub.ReleaseError, "private"):
            pub.load_state(self.state)

    def test_symlink_bundle_file_refused_before_network(self):
        target = self.bundle / "metadata.sig"
        target.unlink()
        target.symlink_to(self.bundle / "metadata.json")
        with self.assertRaises(OSError):
            self.run_publish()
        self.assertEqual(self.matrix.calls, [])

    def test_verifier_command_does_not_take_key_from_bundle(self):
        with mock.patch.object(pub.VERIFIER.__class__, "is_file", return_value=True), \
             mock.patch.object(pub.subprocess, "run", return_value=subprocess.CompletedProcess([], 0, json.dumps(self.report), "")) as call:
            pub.verify(self.bundle)
        command = call.call_args.args[0]
        self.assertEqual(command[-2:], ["bundle", str(self.bundle)])
        self.assertNotIn("--public-key", command)


class PublicHttpTests(unittest.TestCase):
    def test_redirect_is_refused_even_when_body_matches(self):
        data = b"verified public bytes"
        item = {"name": "fixture", "size": len(data), "sha256": hashlib.sha256(data).hexdigest()}
        def curl(command, **kwargs):
            Path(command[command.index("--output") + 1]).write_bytes(data)
            return subprocess.CompletedProcess(command, 0, b"302", b"")
        with mock.patch.object(pub.subprocess, "run", side_effect=curl):
            with self.assertRaisesRegex(pub.ReleaseError, "download verification"):
                pub.check_downloads([item])

    def test_valid_http_response_requires_size_and_hash(self):
        data = b"verified public bytes"
        item = {"name": "fixture", "size": len(data), "sha256": hashlib.sha256(data).hexdigest()}
        def curl(command, **kwargs):
            self.assertIn("--max-filesize", command)
            self.assertNotIn("--location", command)
            Path(command[command.index("--output") + 1]).write_bytes(data)
            return subprocess.CompletedProcess(command, 0, b"200", b"")
        with mock.patch.object(pub.subprocess, "run", side_effect=curl):
            pub.check_downloads([item])
            item["sha256"] = "0" * 64
            with self.assertRaisesRegex(pub.ReleaseError, "download verification"):
                pub.check_downloads([item])

    def test_channel_requires_exact_bytes_and_status_200(self):
        with mock.patch.object(pub.subprocess, "run", return_value=subprocess.CompletedProcess([], 0, b"envelope\n200", b"")):
            pub.check_channel(b"envelope")
        for response in (b"envelope\n302", b"different\n200"):
            with self.subTest(response=response), mock.patch.object(pub.subprocess, "run", return_value=subprocess.CompletedProcess([], 0, response, b"")):
                with self.assertRaisesRegex(pub.ReleaseError, "channel differs"):
                    pub.check_channel(b"envelope")


class RemoteFileTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)
        self.stage = ".pitcrew-linux-" + "a" * 32
        self.base = {"root": str(self.root), "stage": self.stage}
        self.remote("begin", self.base)
        self.data = b"synthetic immutable artifact"
        self.item = {"name": "PitCrew-0.8.9-linux-x64.envelope.json", "size": len(self.data),
                     "sha256": hashlib.sha256(self.data).hexdigest()}

    def remote(self, operation, value=None, *extra, binary=None):
        result = subprocess.run([sys.executable, str(HERE / "linux_release_remote.py"), operation, *extra],
                                input=binary if binary is not None else json.dumps(value).encode(), capture_output=True, timeout=10)
        return result

    def upload(self, data=None):
        return self.remote("upload", None, str(self.root), self.stage, self.item["name"], self.item["sha256"],
                           str(self.item["size"]), binary=self.data if data is None else data)

    def test_real_upload_and_no_overwrite_publication(self):
        self.assertEqual(self.upload().returncode, 0)
        request = {**self.base, "files": [self.item]}
        self.assertEqual(self.remote("commit", request).returncode, 0)
        self.assertEqual((self.root / self.item["name"]).read_bytes(), self.data)
        self.assertEqual(self.remote("commit", request).returncode, 0)  # byte-identical retry
        self.assertEqual(self.remote("cleanup", self.base).returncode, 0)
        self.assertFalse((self.root / self.stage).exists())
        self.assertEqual((self.root / self.item["name"]).read_bytes(), self.data)

    def test_conflicting_destination_is_unchanged(self):
        self.assertEqual(self.upload().returncode, 0)
        target = self.root / self.item["name"]
        target.write_bytes(b"previous data")
        self.assertNotEqual(self.remote("commit", {**self.base, "files": [self.item]}).returncode, 0)
        self.assertEqual(target.read_bytes(), b"previous data")

    def test_linked_destination_is_refused(self):
        self.assertEqual(self.upload().returncode, 0)
        other = self.root / "other"
        other.write_bytes(self.data)
        (self.root / self.item["name"]).symlink_to(other)
        self.assertNotEqual(self.remote("commit", {**self.base, "files": [self.item]}).returncode, 0)

    def test_bad_upload_hash_never_publishes(self):
        self.assertNotEqual(self.upload(b"corrupt").returncode, 0)
        self.assertFalse((self.root / self.item["name"]).exists())


if __name__ == "__main__":
    unittest.main()
