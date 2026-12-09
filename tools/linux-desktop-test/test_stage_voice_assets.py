import hashlib
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import stage_voice_assets as voices


class StageVoiceAssetsTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory(prefix='pitcrew-public-voices-')
        self.root = Path(self.temporary.name)
        self.source = self.root / 'source'
        self.source.mkdir()
        for folder, names in (('supertonic-3', voices.SUPERTONIC), ('wake-word', voices.WAKE_WORD),
                              ('espeak-ng-data', voices.ESPEAK_REQUIRED)):
            for name in names:
                path = self.source / folder / name
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_text(f'public fixture {folder}/{name}', encoding='utf-8')
        nested = self.source / 'espeak-ng-data' / 'voices' / '!v' / 'Mr serious'
        nested.parent.mkdir(parents=True)
        nested.write_text('public fixture with space', encoding='utf-8')
        self.manifest = self.root / 'hashes'
        self.write_manifest()

    def tearDown(self):
        self.temporary.cleanup()

    def write_manifest(self):
        rows = []
        for path in sorted(self.source.rglob('*')):
            if path.is_file():
                rows.append(f'{hashlib.sha256(path.read_bytes()).hexdigest()}  {path.relative_to(self.source).as_posix()}')
        self.manifest.write_text('\n'.join(rows) + '\n', encoding='utf-8')

    def test_only_pinned_public_files_are_copied(self):
        (self.source / 'Speech').mkdir()
        (self.source / 'Speech' / 'private').write_text('not public')
        (self.source / 'supertonic-3' / 'private').write_text('not public')
        (self.source / 'espeak-ng-data' / 'private').write_text('not public')
        destination = self.root / 'staged'
        count = voices.stage(self.source, destination, self.manifest)
        self.assertEqual(count + 1, len(list(destination.rglob('*'))) - len([p for p in destination.rglob('*') if p.is_dir()]))
        self.assertFalse((destination / 'Speech').exists())
        self.assertFalse((destination / 'supertonic-3' / 'private').exists())
        self.assertFalse((destination / 'espeak-ng-data' / 'private').exists())
        self.assertEqual((destination / 'SHA256SUMS.txt').read_text(), self.manifest.read_text())
        self.assertTrue((destination / 'espeak-ng-data' / 'voices' / '!v' / 'Mr serious').is_file())

    def test_modified_or_missing_model_fails(self):
        model = self.source / 'supertonic-3' / voices.SUPERTONIC[0]
        model.write_text('altered')
        with self.assertRaisesRegex(ValueError, 'checksum mismatch'):
            voices.stage(self.source, manifest=self.manifest)
        model.unlink()
        with self.assertRaisesRegex(ValueError, 'Missing required'):
            voices.stage(self.source, manifest=self.manifest)

    def test_linked_file_or_directory_is_refused(self):
        target = self.source / 'espeak-ng-data' / 'voices' / '!v' / 'Mr serious'
        original = target.read_bytes()
        external = self.root / 'external'
        external.write_bytes(original)
        target.unlink()
        target.symlink_to(external)
        with self.assertRaisesRegex(ValueError, 'not a nonempty regular file'):
            voices.stage(self.source, manifest=self.manifest)
        target.unlink()
        target.write_bytes(original)
        folder = self.source / 'espeak-ng-data' / 'voices'
        moved = self.root / 'elsewhere'
        folder.rename(moved)
        folder.symlink_to(moved, target_is_directory=True)
        with self.assertRaisesRegex(ValueError, 'not a real directory'):
            voices.stage(self.source, manifest=self.manifest)

    def test_existing_destination_is_untouched(self):
        destination = self.root / 'staged'
        destination.mkdir()
        sentinel = destination / 'keep'
        sentinel.write_text('original')
        with self.assertRaisesRegex(ValueError, 'already exists'):
            voices.stage(self.source, destination, self.manifest)
        self.assertEqual(sentinel.read_text(), 'original')

    def test_bad_manifest_and_incomplete_manifest_are_refused(self):
        original = self.manifest.read_text()
        for line in ('0' * 64 + '  espeak-ng-data/../outside', '0' * 64 + '  espeak-ng-data//foo',
                     '0' * 64 + '  /outside', original.splitlines()[0]):
            self.manifest.write_text(original + line + '\n')
            with self.assertRaises(ValueError):
                voices.stage(self.source, manifest=self.manifest)
        self.manifest.write_text(original.replace(original.splitlines()[0] + '\n', '', 1))
        with self.assertRaises(ValueError):
            voices.stage(self.source, manifest=self.manifest)

    def test_post_copy_hash_detects_a_changed_file(self):
        real_copy = voices.shutil.copyfile
        def corrupt(source, destination, **kwargs):
            result = real_copy(source, destination, **kwargs)
            Path(destination).write_text('changed after source validation')
            return result
        with patch.object(voices.shutil, 'copyfile', side_effect=corrupt):
            with self.assertRaisesRegex(ValueError, 'Staged voice asset checksum mismatch'):
                voices.stage(self.source, self.root / 'staged', self.manifest)


if __name__ == '__main__':
    unittest.main()
