"""The release package must not silently contain an older bridge than its source."""
import hashlib
from pathlib import Path
import tempfile
import unittest

from verify_inputs import verify


class BridgeProvenanceTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='pitcrew-bridge-record-')
        self.root = Path(self.temp.name)
        (self.root / 'bin').mkdir()
        for name in ('bridge.c', 'build.sh', 'bin/pitcrew-proton-bridge.exe'):
            (self.root / name).write_bytes(('fixture:' + name).encode())
        self.record()

    def tearDown(self):
        self.temp.cleanup()

    def record(self):
        names = ('bridge.c', 'build.sh', 'bin/pitcrew-proton-bridge.exe')
        (self.root / 'runtime.sha256').write_text(''.join(
            hashlib.sha256((self.root / name).read_bytes()).hexdigest() + '  ' + name + '\n' for name in names), encoding='ascii')

    def test_complete_record_matches(self):
        self.assertEqual(len(verify(self.root)), 3)

    def test_changed_source_script_or_binary_is_rejected(self):
        for name in ('bridge.c', 'build.sh', 'bin/pitcrew-proton-bridge.exe'):
            with self.subTest(name=name):
                path = self.root / name
                before = path.read_bytes()
                path.write_bytes(before + b'changed')
                with self.assertRaises(ValueError):
                    verify(self.root)
                path.write_bytes(before)

    def test_incomplete_or_duplicate_record_is_rejected(self):
        record = self.root / 'runtime.sha256'
        lines = record.read_text(encoding='ascii').splitlines()
        for modified in (lines[:-1], lines + [lines[0]]):
            record.write_text('\n'.join(modified) + '\n', encoding='ascii')
            with self.assertRaises(ValueError):
                verify(self.root)

    def test_symlink_outside_source_is_rejected(self):
        target = self.root.parent / (self.root.name + '-outside')
        try:
            target.write_bytes((self.root / 'bridge.c').read_bytes())
            (self.root / 'bridge.c').unlink()
            (self.root / 'bridge.c').symlink_to(target)
            with self.assertRaises(ValueError):
                verify(self.root)
        finally:
            target.unlink(missing_ok=True)


if __name__ == '__main__':
    unittest.main()
