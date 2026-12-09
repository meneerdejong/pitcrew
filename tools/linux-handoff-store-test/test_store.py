#!/usr/bin/env python3
"""Exercise atomic directory publication using only synthetic files in a fresh private root."""
import errno
import os
from pathlib import Path
import selectors
import signal
import subprocess
import sys
import tempfile
import unittest
from unittest import mock
import uuid

import store

PACKAGE = b'synthetic package bytes\n'
RECEIPT = b'synthetic receipt: no authenticity implied\n'


def generated(prefix):
    return prefix + '-' + uuid.uuid4().hex


def child():
    # This worker only creates synthetic data below the parent's recognizable temporary root.
    root, pending, ready = sys.argv[2:5]
    path = Path(root)
    if path.parent != Path('/tmp') or not path.name.startswith('pitcrew-handoff-store-test-'):
        raise ValueError('Worker accepts only this fixture temporary root')
    fd = store.open_root(root)
    try:
        store.prepare(fd, pending, PACKAGE, RECEIPT)
        print('STAGED', flush=True)
        if sys.stdin.readline().strip() != 'commit':
            return 2

        def after_rename():
            print('RENAMED', flush=True)
            if sys.stdin.readline().strip() != 'sync':
                raise OSError('fixture interrupted before directory sync')

        try:
            store.commit(fd, pending, ready, before_sync=after_rename)
        except FileExistsError:
            print('EXISTS', flush=True)
            return 3
        print('SYNCED', flush=True)
        sys.stdin.readline()
        return 0
    finally:
        os.close(fd)


class HandoffStoreTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='pitcrew-handoff-store-test-', dir='/tmp')
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.fd = store.open_root(self.root)
        self.addCleanup(os.close, self.fd)

    def stage(self):
        pending, ready = generated('pending'), generated('ready')
        store.prepare(self.fd, pending, PACKAGE, RECEIPT)
        return pending, ready

    def worker(self, ready):
        pending = generated('pending')
        process = subprocess.Popen([sys.executable, __file__, '--worker', str(self.root), pending, ready],
                                   stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                                   text=True, bufsize=1)
        self.addCleanup(self.stop, process)
        self.assertEqual(self.line(process), 'STAGED')
        return process, pending

    @staticmethod
    def stop(process):
        if process.poll() is None:
            process.kill()
        process.communicate(timeout=10)

    def line(self, process):
        with selectors.DefaultSelector() as selector:
            selector.register(process.stdout, selectors.EVENT_READ)
            self.assertTrue(selector.select(10), 'Worker failed to report its phase')
            line = process.stdout.readline()
        self.assertTrue(line, 'Worker closed its output before reporting its phase')
        return line.strip()

    def tell(self, process, value):
        process.stdin.write(value + '\n')
        process.stdin.flush()

    def test_pair_is_published_and_read_from_private_directory(self):
        pending, ready = self.stage()
        self.assertFalse((self.root / ready).exists())
        store.commit(self.fd, pending, ready)
        self.assertFalse((self.root / pending).exists())
        self.assertEqual(store.read_ready(self.fd, ready), (PACKAGE, RECEIPT))
        self.assertEqual((self.root / ready).stat().st_mode & 0o777, 0o700)
        for name in ('package.bin', 'receipt.bin'):
            self.assertEqual((self.root / ready / name).stat().st_mode & 0o777, 0o600)

    def test_existing_target_and_dangling_symlink_are_never_replaced(self):
        for linked in (False, True):
            with self.subTest(symlink=linked):
                pending, ready = self.stage()
                target = self.root / ready
                if linked:
                    target.symlink_to('missing-target')
                else:
                    target.mkdir(mode=0o700)
                    (target / 'sentinel').write_text('unchanged')
                with self.assertRaises(FileExistsError):
                    store.commit(self.fd, pending, ready)
                self.assertTrue((self.root / pending).is_dir())
                if linked:
                    self.assertTrue(target.is_symlink())
                else:
                    self.assertEqual((target / 'sentinel').read_text(), 'unchanged')

    def test_nonprivate_root_and_root_symlink_are_rejected(self):
        self.root.chmod(0o755)
        try:
            with self.assertRaises(OSError):
                store.open_root(self.root)
        finally:
            self.root.chmod(0o700)
        link = self.root / 'link'
        link.symlink_to(self.root, target_is_directory=True)
        with self.assertRaises(OSError):
            store.open_root(link)

    def test_symlink_file_and_hardlink_are_not_read_as_receipt(self):
        for kind in ('symlink', 'hardlink'):
            with self.subTest(kind=kind):
                pending, ready = self.stage()
                store.commit(self.fd, pending, ready)
                path = self.root / ready / 'receipt.bin'
                path.unlink()
                if kind == 'symlink':
                    path.symlink_to('package.bin')
                else:
                    os.link(self.root / ready / 'package.bin', path)
                with self.assertRaises(OSError):
                    store.read_ready(self.fd, ready)

    def test_anchored_parent_does_not_follow_a_replaced_path(self):
        outside = self.root / 'outside'
        outside.mkdir(mode=0o700)
        root_path = self.root / 'inside'
        root_path.mkdir(mode=0o700)
        fd = store.open_root(root_path)
        try:
            moved = self.root / 'moved'
            root_path.rename(moved)
            root_path.symlink_to(outside, target_is_directory=True)
            pending, ready = generated('pending'), generated('ready')
            store.prepare(fd, pending, PACKAGE, RECEIPT)
            store.commit(fd, pending, ready)
            self.assertEqual(store.read_ready(fd, ready), (PACKAGE, RECEIPT))
            self.assertTrue((moved / ready).exists())
            self.assertEqual(list(outside.iterdir()), [])
        finally:
            os.close(fd)

    def test_failed_parent_sync_is_uncertain_and_final_is_not_deleted(self):
        pending, ready = self.stage()
        original_fsync, original_rename = os.fsync, store._renameat2
        renamed = False
        def rename(*args):
            nonlocal renamed
            result = original_rename(*args)
            renamed = result == 0
            return result
        def fail_after_rename(fd):
            if fd == self.fd and renamed:
                raise OSError(errno.EIO, 'synthetic directory fsync error')
            return original_fsync(fd)
        with mock.patch.object(store, '_renameat2', side_effect=rename), mock.patch.object(store.os, 'fsync', side_effect=fail_after_rename):
            with self.assertRaises(store.PublicationUncertain):
                store.commit(self.fd, pending, ready)
        self.assertEqual(store.read_ready(self.fd, ready), (PACKAGE, RECEIPT))
        os.fsync(self.fd)  # Recovery resyncs and still must separately reverify actual signatures.

    def test_staging_fsync_failure_does_not_publish_and_can_be_discarded(self):
        pending, ready = generated('pending'), generated('ready')
        with mock.patch.object(store.os, 'fsync', side_effect=OSError(errno.EIO, 'synthetic file sync error')):
            with self.assertRaises(OSError):
                store.prepare(self.fd, pending, PACKAGE, RECEIPT)
        self.assertFalse((self.root / ready).exists())
        self.assertTrue((self.root / pending).is_dir())
        store.discard(self.fd, pending)
        self.assertFalse((self.root / pending).exists())

    def test_commit_resync_failure_prevents_rename(self):
        pending, ready = self.stage()
        # An independently recovered or modified pending directory cannot assume that its
        # previous preparation synced the current files. Fail the commit-time resync.
        with mock.patch.object(store.os, 'fsync', side_effect=OSError(errno.EIO, 'synthetic file sync error')):
            with self.assertRaises(OSError):
                store.commit(self.fd, pending, ready)
        self.assertFalse((self.root / ready).exists())
        self.assertTrue((self.root / pending).is_dir())
        store.discard(self.fd, pending)

    def test_unsupported_or_cross_device_rename_never_falls_back_to_copy(self):
        for failure in ('unavailable', 'cross-device'):
            with self.subTest(failure=failure):
                pending, ready = self.stage()
                def cross_device(*_):
                    store.ctypes.set_errno(errno.EXDEV)
                    return -1
                with mock.patch.object(store, '_renameat2', None if failure == 'unavailable' else cross_device):
                    with self.assertRaises(OSError) as error:
                        store.commit(self.fd, pending, ready)
                self.assertEqual(error.exception.errno, errno.ENOSYS if failure == 'unavailable' else errno.EXDEV)
                self.assertFalse((self.root / ready).exists())
                self.assertTrue((self.root / pending).is_dir())
                store.discard(self.fd, pending)

    def test_interruption_at_rename_is_uncertain_even_if_move_completed(self):
        pending, ready = self.stage()
        real_rename = store._renameat2
        def interrupted_after_move(*args):
            self.assertEqual(real_rename(*args), 0)
            raise KeyboardInterrupt('synthetic asynchronous interruption')
        with mock.patch.object(store, '_renameat2', side_effect=interrupted_after_move):
            with self.assertRaises(store.PublicationUncertain):
                store.commit(self.fd, pending, ready)
        self.assertEqual(store.read_ready(self.fd, ready), (PACKAGE, RECEIPT))
        self.assertFalse((self.root / pending).exists())

    def test_incomplete_extra_and_linked_staging_cannot_be_published(self):
        for damage in ('missing', 'extra', 'symlink', 'hardlink', 'fifo'):
            with self.subTest(damage=damage):
                pending, ready = self.stage()
                stage = self.root / pending
                if damage == 'missing':
                    (stage / 'receipt.bin').unlink()
                elif damage == 'extra':
                    (stage / 'unexpected').write_bytes(b'leave this alone')
                else:
                    (stage / 'receipt.bin').unlink()
                    if damage == 'symlink':
                        (stage / 'receipt.bin').symlink_to('package.bin')
                    elif damage == 'fifo':
                        os.mkfifo(stage / 'receipt.bin', 0o600)
                    else:
                        os.link(stage / 'package.bin', stage / 'receipt.bin')
                with self.assertRaises(OSError):
                    store.commit(self.fd, pending, ready)
                self.assertFalse((self.root / ready).exists())
                self.assertTrue(stage.exists())

    def test_discard_only_removes_known_private_staging_entries(self):
        pending, _ = self.stage()
        store.discard(self.fd, pending)
        self.assertFalse((self.root / pending).exists())
        pending, _ = self.stage()
        extra = self.root / pending / 'do-not-remove'
        extra.write_text('keep')
        with self.assertRaises(OSError):
            store.discard(self.fd, pending)
        self.assertEqual(extra.read_text(), 'keep')

    def test_discard_does_not_unlink_entry_created_after_enumeration(self):
        pending, _ = self.stage()
        extra = self.root / pending / 'late-sentinel'
        real_listdir = os.listdir
        def add_after_enumeration(fd):
            entries = real_listdir(fd)
            extra.write_text('keep')
            return entries
        with mock.patch.object(store.os, 'listdir', side_effect=add_after_enumeration):
            with self.assertRaises(OSError):
                store.discard(self.fd, pending)
        self.assertEqual(extra.read_text(), 'keep')

    def test_parent_kills_process_before_rename(self):
        ready = generated('ready')
        process, pending = self.worker(ready)
        process.kill()
        self.assertEqual(process.wait(timeout=10), -signal.SIGKILL)
        self.assertFalse((self.root / ready).exists())
        self.assertTrue((self.root / pending).is_dir())
        store.discard(self.fd, pending)

    def test_parent_kills_process_after_rename_before_parent_sync(self):
        ready = generated('ready')
        process, pending = self.worker(ready)
        self.tell(process, 'commit')
        self.assertEqual(self.line(process), 'RENAMED')
        process.kill()
        self.assertEqual(process.wait(timeout=10), -signal.SIGKILL)
        self.assertFalse((self.root / pending).exists())
        self.assertEqual(store.read_ready(self.fd, ready), (PACKAGE, RECEIPT))
        os.fsync(self.fd)  # Visible bytes are not a signature check or proof of power-loss durability.

    def test_parent_kills_process_after_parent_sync(self):
        ready = generated('ready')
        process, pending = self.worker(ready)
        self.tell(process, 'commit')
        self.assertEqual(self.line(process), 'RENAMED')
        self.tell(process, 'sync')
        self.assertEqual(self.line(process), 'SYNCED')
        process.kill()
        self.assertEqual(process.wait(timeout=10), -signal.SIGKILL)
        self.assertFalse((self.root / pending).exists())
        self.assertEqual(store.read_ready(self.fd, ready), (PACKAGE, RECEIPT))

    def test_two_processes_cannot_both_publish_same_name(self):
        ready = generated('ready')
        first, first_pending = self.worker(ready)
        second, second_pending = self.worker(ready)
        self.tell(first, 'commit')
        self.assertEqual(self.line(first), 'RENAMED')
        self.tell(second, 'commit')
        self.assertEqual(self.line(second), 'EXISTS')
        self.assertEqual(second.wait(timeout=10), 3)
        self.tell(first, 'sync')
        self.assertEqual(self.line(first), 'SYNCED')
        self.tell(first, 'exit')
        self.assertEqual(first.wait(timeout=10), 0)
        self.assertFalse((self.root / first_pending).exists())
        self.assertTrue((self.root / second_pending).is_dir())
        self.assertEqual(store.read_ready(self.fd, ready), (PACKAGE, RECEIPT))
        store.discard(self.fd, second_pending)


if __name__ == '__main__':
    if len(sys.argv) == 5 and sys.argv[1] == '--worker':
        sys.exit(child())
    unittest.main()
