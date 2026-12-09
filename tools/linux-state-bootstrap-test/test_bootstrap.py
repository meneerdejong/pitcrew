import errno
import multiprocessing
import os
from pathlib import Path
import stat
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.dont_write_bytecode = True
import bootstrap as b


def contender(root, start, result):
    fd = os.open(root, os.O_RDONLY | os.O_DIRECTORY)
    try:
        start.wait(10)
        try:
            result.put(('ok', b.bootstrap(fd, '/state', '/home', first_setup=True)))
        except FileExistsError:
            result.put(('exists', None))
        except BaseException as ex:
            result.put(('error', repr(ex)))
    finally:
        os.close(fd)


class BootstrapTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='pitcrew-bootstrap-fixture-')
        self.root = Path(self.temp.name)
        os.chmod(self.root, 0o700)
        self.fd = os.open(self.root, os.O_RDONLY | os.O_DIRECTORY)
        for path in ('state', 'home', 'home/.local', 'home/.local/state', 'outside'):
            (self.root / path).mkdir(mode=0o700)
        (self.root / 'outside' / 'sentinel').write_text('untouched')

    def tearDown(self):
        os.close(self.fd)
        self.temp.cleanup()

    def run_boot(self, xdg='/state', home='/home', first=True, identity=None, **kw):
        return b.bootstrap(self.fd, xdg, home, first_setup=first, expected_identity=identity, **kw)

    def test_first_setup_requires_explicit_boolean(self):
        for decision in ('false', 1, None):
            with self.subTest(decision=decision), self.assertRaises(ValueError):
                self.run_boot(first=decision)
        self.assertEqual(list((self.root/'state').iterdir()), [])

    def test_first_setup_and_existing_identity(self):
        identity = self.run_boot()
        self.assertEqual(self.run_boot(first=False, identity=identity), identity)
        self.assertEqual(stat.S_IMODE((self.root/'state/pitcrew-fixture').stat().st_mode), 0o700)
        self.assertEqual(stat.S_IMODE((self.root/'state/pitcrew-fixture/identity').stat().st_mode), 0o600)

    def test_empty_and_relative_xdg_use_home(self):
        for xdg in ('', None, 'relative/state'):
            with self.subTest(xdg=xdg):
                self.assertEqual(b.selected_state(xdg, '/home'), '/home/.local/state')
        identity = self.run_boot(xdg='relative/state')
        self.assertEqual((self.root/'home/.local/state/pitcrew-fixture/identity').read_text(), identity)
        self.assertFalse((self.root/'state/pitcrew-fixture').exists())

    def test_no_silent_fallback_for_missing_absolute(self):
        with self.assertRaises(OSError):
            self.run_boot(xdg='/missing')
        self.assertFalse((self.root/'home/.local/state/pitcrew-fixture').exists())

    def test_invalid_path_rejected(self):
        for xdg in ('/state/../outside', '/state/./x', '/state//x', '/state\0x'):
            with self.subTest(xdg=xdg), self.assertRaises(ValueError):
                self.run_boot(xdg=xdg)
        with self.assertRaises(ValueError):
            self.run_boot(xdg='', home='relative')

    def test_existing_but_missing_or_changed_identity_fails(self):
        with self.assertRaises((OSError, ValueError)):
            self.run_boot(first=False, identity='a'*32)
        identity = self.run_boot()
        with self.assertRaises(PermissionError):
            self.run_boot(first=False, identity='b'*32)
        with self.assertRaises(ValueError):
            self.run_boot(first=False, identity=identity + '\n')
        (self.root/'state/pitcrew-fixture/identity').unlink()
        with self.assertRaises(OSError):
            self.run_boot(first=False, identity=identity)
        self.assertFalse((self.root/'home/.local/state/pitcrew-fixture').exists())

    def test_first_setup_cannot_overwrite_existing(self):
        identity = self.run_boot()
        with self.assertRaises(b.AlreadyInitialized) as caught:
            self.run_boot()
        self.assertRegex(caught.exception.pending, r'^pending-[a-f0-9]{32}$')
        self.assertTrue((self.root/'state'/caught.exception.pending/'identity').exists())
        self.assertEqual(self.run_boot(first=False, identity=identity), identity)
        self.assertEqual((self.root/'outside/sentinel').read_text(), 'untouched')

    def test_unsafe_directory_is_not_modified(self):
        os.chmod(self.root/'state', 0o775)
        with self.assertRaises(PermissionError):
            self.run_boot()
        self.assertEqual(stat.S_IMODE((self.root/'state').stat().st_mode), 0o775)
        self.assertEqual(list((self.root/'state').iterdir()), [])

    def test_symlinks_at_each_component_fail(self):
        os.symlink('outside', self.root/'linked')
        os.symlink('../../outside', self.root/'home/.local/linked')
        for path in ('/linked', '/home/.local/linked'):
            with self.subTest(path=path), self.assertRaises(OSError):
                self.run_boot(xdg=path)
        self.assertEqual((self.root/'outside/sentinel').read_text(), 'untouched')

    def test_replacement_just_before_open_cannot_redirect(self):
        def replace(index, parent, part):
            if part == 'state':
                os.rename('state', 'moved', src_dir_fd=parent, dst_dir_fd=parent)
                os.symlink('outside', 'state', dir_fd=parent)
        with self.assertRaises(OSError):
            self.run_boot(before_open=replace)
        self.assertEqual((self.root/'outside/sentinel').read_text(), 'untouched')
        self.assertFalse((self.root/'outside/pitcrew-fixture').exists())

    def test_exdev_and_unsupported_fail_closed_without_fallback(self):
        for code in (errno.EXDEV, errno.ENOSYS):
            def unavailable(parent, name, flags):
                raise OSError(code, os.strerror(code))
            with self.subTest(code=code), self.assertRaises(OSError):
                self.run_boot(opener=unavailable)
        self.assertFalse((self.root/'home/.local/state/pitcrew-fixture').exists())

    def test_marker_symlink_hardlink_and_unsafe_mode_rejected(self):
        identity = self.run_boot()
        marker = self.root/'state/pitcrew-fixture/identity'
        marker.unlink()
        marker.symlink_to('../../outside/sentinel')
        with self.assertRaises(OSError): self.run_boot(first=False, identity=identity)
        marker.unlink()
        marker.write_text(identity)
        os.chmod(marker, 0o600)
        os.link(marker, self.root/'outside/hardlink')
        with self.assertRaises(PermissionError): self.run_boot(first=False, identity=identity)
        (self.root/'outside/hardlink').unlink()
        os.chmod(marker, 0o644)
        with self.assertRaises(PermissionError): self.run_boot(first=False, identity=identity)
        self.assertEqual((self.root/'outside/sentinel').read_text(), 'untouched')

    def test_after_rename_error_is_uncertain_and_final_preserved(self):
        def fail(): raise OSError('injected parent fsync failure')
        with self.assertRaises(b.Uncertain) as caught:
            self.run_boot(after_rename=fail)
        self.assertRegex(caught.exception.pending, r'^pending-[a-f0-9]{32}$')
        self.assertEqual((self.root/'state/pitcrew-fixture/identity').read_text(), caught.exception.candidate)
        final = self.root/'state/pitcrew-fixture/identity'
        original = final.read_bytes()
        # A crashed caller without an independently retained identity cannot resume.
        with self.assertRaises(ValueError): self.run_boot(first=False, identity=None)
        with self.assertRaises(FileExistsError): self.run_boot()
        self.assertEqual(final.read_bytes(), original)

    def test_file_exists_after_rename_is_uncertain_not_conflict(self):
        def fail(): raise FileExistsError('injected after publication')
        with self.assertRaises(b.Uncertain) as caught:
            self.run_boot(after_rename=fail)
        self.assertIsInstance(caught.exception.__cause__, FileExistsError)
        marker = self.root/'state/pitcrew-fixture/identity'
        self.assertEqual(marker.read_text(), caught.exception.candidate)

    def test_stage_sync_failure_reports_pending_without_cleanup(self):
        with patch.object(b.os, 'fsync', side_effect=OSError('injected sync failure')):
            with self.assertRaises(b.Uncertain) as caught:
                self.run_boot()
        stage = self.root/'state'/caught.exception.pending
        self.assertTrue(stage.is_dir())
        self.assertFalse((self.root/'state/pitcrew-fixture').exists())
        self.assertEqual((self.root/'outside/sentinel').read_text(), 'untouched')

    def test_competing_first_setups_do_not_overwrite(self):
        ctx = multiprocessing.get_context('fork')
        start, result = ctx.Event(), ctx.Queue()
        workers = [ctx.Process(target=contender, args=(str(self.root), start, result)) for _ in range(2)]
        for p in workers: p.start()
        start.set()
        outcomes = [result.get(timeout=10) for _ in workers]
        for p in workers:
            p.join(10)
            self.assertEqual(p.exitcode, 0)
        self.assertEqual(sorted(x[0] for x in outcomes), ['exists', 'ok'])
        winner = next(x[1] for x in outcomes if x[0] == 'ok')
        self.assertEqual(self.run_boot(first=False, identity=winner), winner)


if __name__ == '__main__':
    unittest.main(verbosity=2)
