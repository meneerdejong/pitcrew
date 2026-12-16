"""Synthetic packages test exact-byte upstream evidence staging without network."""
import base64
import hashlib
import json
from pathlib import Path
from unittest import TestCase, main, mock
import zipfile

import stage_upstream_evidence as evidence
import test_inventory


class UpstreamEvidenceTests(TestCase):
    def setUp(self):
        self.fixture = test_inventory.InventoryTests('test_namespaced_licence_and_real_bundled_bytes')
        self.fixture.setUp()
        self.addCleanup(self.fixture.doCleanups)
        f = self.fixture
        self.spec = f.package / 'example.nuspec'
        self.spec.write_text('<package><metadata><id>Example</id><version>1.0.0</version>'
                             '<authors>Author</authors></metadata></package>', encoding='utf-8')
        self.archive = f.package / 'example.1.0.0.nupkg'
        self._archive(b'library bytes')
        self.sources = f.root / 'sources'
        (self.sources / 'upstream').mkdir(parents=True)
        self.text = self.sources / 'upstream' / 'Example-1.0.0.txt'
        self.text.write_bytes(b'synthetic upstream text')
        revision = 'a' * 40
        self.entry = {'package': 'Example/1.0.0', 'archiveSha256': self._sha(self.archive),
                      'nuspecSha256': self._sha(self.spec), 'asset': 'lib/Example.dll',
                      'assetSha256': self._sha(f.package / 'lib' / 'Example.dll'),
                      'text': 'upstream/Example-1.0.0.txt', 'textSha256': self._sha(self.text),
                      'sourceRevision': revision,
                      'sourceUrl': 'https://raw.githubusercontent.com/example/project/' + revision + '/LICENSE',
                      'basis': 'Synthetic fixture; source and binary relationship is not verified.'}
        self.manifest = self.sources / 'evidence.json'
        self._manifest()
        self.destination = f.bundle / 'Licenses' / 'UpstreamEvidence'

    @staticmethod
    def _sha(path):
        return hashlib.sha256(path.read_bytes()).hexdigest()

    def _archive(self, asset):
        with zipfile.ZipFile(self.archive, 'w') as z:
            z.writestr('Example.nuspec', self.spec.read_bytes())
            z.writestr('lib/Example.dll', asset)
        (self.fixture.package / (self.archive.name + '.sha512')).write_text(
            base64.b64encode(hashlib.sha512(self.archive.read_bytes()).digest()).decode(), encoding='ascii')

    def _manifest(self):
        self.manifest.write_text(json.dumps({'schema': 1, 'entries': [self.entry]}), encoding='utf-8')

    def _stage(self):
        f = self.fixture
        return evidence.stage(f.deps, f.packages, f.bundle, self.destination, manifest=self.manifest)

    def test_offline_exact_inputs_stage_without_overwrite(self):
        with mock.patch('socket.socket', side_effect=AssertionError('network access is forbidden')):
            self.assertEqual(self._stage(), 1)
        copied = self.destination / 'Example' / '1.0.0' / 'UPSTREAM-LICENSE.txt'
        self.assertEqual(copied.read_bytes(), b'synthetic upstream text')
        index = json.loads((self.destination / 'index.json').read_text(encoding='utf-8'))
        self.assertEqual(index['files'][0]['selection'], 'upstream-version-evidence')
        self.assertIn('not independently verified', index['note'])
        with self.assertRaisesRegex(ValueError, 'already exists'):
            self._stage()
        self.assertEqual(copied.read_bytes(), b'synthetic upstream text')

    def test_large_assembly_is_streamed_under_asset_limit_not_text_limit(self):
        asset = b'b' * (2 * 1024 * 1024)
        (self.fixture.package / 'lib' / 'Example.dll').write_bytes(asset)
        (self.fixture.bundle / 'Example.dll').write_bytes(asset)
        self._archive(asset)
        self.entry['archiveSha256'] = self._sha(self.archive)
        self.entry['assetSha256'] = hashlib.sha256(asset).hexdigest()
        self._manifest()
        self.assertEqual(self._stage(), 1)

    def test_changed_bundle_binary_fails_before_output(self):
        (self.fixture.bundle / 'Example.dll').write_bytes(b'different')
        with self.assertRaises(ValueError):
            self._stage()
        self.assertFalse(self.destination.exists())

    def test_changed_archive_is_refused_even_when_local_cache_hash_is_updated(self):
        with zipfile.ZipFile(self.archive, 'a') as z:
            z.writestr('unreviewed', b'changed')
        (self.fixture.package / (self.archive.name + '.sha512')).write_text(
            base64.b64encode(hashlib.sha512(self.archive.read_bytes()).digest()).decode(), encoding='ascii')
        with self.assertRaisesRegex(ValueError, 'archive differs'):
            self._stage()
        self.assertFalse(self.destination.exists())

    def test_archive_binary_must_match_even_if_archive_hash_is_revised(self):
        self._archive(b'another binary')
        self.entry['archiveSha256'] = self._sha(self.archive)
        self._manifest()
        with self.assertRaisesRegex(ValueError, 'archive metadata or binary'):
            self._stage()
        self.assertFalse(self.destination.exists())

    def test_changed_nuspec_or_upstream_text_is_refused(self):
        self.spec.write_text(self.spec.read_text() + ' ', encoding='utf-8')
        with self.assertRaises(ValueError):
            self._stage()
        self.assertFalse(self.destination.exists())
        self.spec.write_text(self.spec.read_text().rstrip(), encoding='utf-8')
        self.text.write_bytes(b'substituted upstream text')
        with self.assertRaisesRegex(ValueError, 'Upstream text differs'):
            self._stage()
        self.assertFalse(self.destination.exists())

    def test_different_package_version_is_not_relabelled(self):
        self.entry['package'] = 'Example/1.0.1'
        self._manifest()
        with self.assertRaisesRegex(ValueError, 'missing or unresolved'):
            self._stage()
        self.assertFalse(self.destination.exists())

    def test_symlinked_evidence_or_destination_parent_is_refused(self):
        target = self.fixture.root / 'outside.txt'
        target.write_bytes(self.text.read_bytes())
        self.text.unlink()
        self.text.symlink_to(target)
        with self.assertRaises(ValueError):
            self._stage()
        self.assertFalse(self.destination.exists())
        self.text.unlink()
        self.text.write_bytes(target.read_bytes())
        external = self.fixture.root / 'external'
        external.mkdir()
        (self.fixture.bundle / 'Licenses').rmdir()
        (self.fixture.bundle / 'Licenses').symlink_to(external, target_is_directory=True)
        with self.assertRaises(ValueError):
            self._stage()
        self.assertEqual(list(external.iterdir()), [])

    def test_manifest_cannot_escape_or_duplicate_records(self):
        self.entry['text'] = '../outside.txt'
        self._manifest()
        with self.assertRaises(ValueError):
            self._stage()
        self.entry['text'] = 'upstream/Example-1.0.0.txt'
        self.manifest.write_text(json.dumps({'schema': 1, 'entries': [self.entry, self.entry]}), encoding='utf-8')
        with self.assertRaisesRegex(ValueError, 'Duplicate evidence package'):
            self._stage()
        self.assertFalse(self.destination.exists())

    def test_versioned_upstream_lowercase_license_is_staged_offline(self):
        self.entry['sourceUrl'] = self.entry['sourceUrl'].removesuffix('/LICENSE') + '/license.txt'
        self._manifest()
        with mock.patch('socket.socket', side_effect=AssertionError('network access is forbidden')):
            self.assertEqual(self._stage(), 1)
        index = json.loads((self.destination / 'index.json').read_text(encoding='utf-8'))
        self.assertEqual(index['files'][0]['sourceUrl'], self.entry['sourceUrl'])

    def test_versioned_upstream_license_txt_is_staged_offline(self):
        self.entry['sourceUrl'] = self.entry['sourceUrl'].removesuffix('/LICENSE') + '/LICENSE.txt'
        self._manifest()
        with mock.patch('socket.socket', side_effect=AssertionError('network access is forbidden')):
            self.assertEqual(self._stage(), 1)
        index = json.loads((self.destination / 'index.json').read_text(encoding='utf-8'))
        self.assertEqual(index['files'][0]['sourceUrl'], self.entry['sourceUrl'])

    def test_versioned_upstream_license_html_is_staged_as_unchanged_text(self):
        self.entry['sourceUrl'] = self.entry['sourceUrl'].removesuffix('/LICENSE') + '/License.html'
        original = self.text.read_bytes()
        self._manifest()
        with mock.patch('socket.socket', side_effect=AssertionError('network access is forbidden')):
            self.assertEqual(self._stage(), 1)
        self.assertEqual((self.destination / 'Example' / '1.0.0' / 'UPSTREAM-LICENSE.txt').read_bytes(), original)

    def test_upstream_license_url_must_be_pinned_without_query_or_other_file(self):
        for suffix in ('/license.txt?branch=main', '/LICENSE.bak', '/another.txt'):
            with self.subTest(suffix=suffix):
                self.entry['sourceUrl'] = ('https://raw.githubusercontent.com/example/project/'
                                           + self.entry['sourceRevision'] + suffix)
                self._manifest()
                with self.assertRaisesRegex(ValueError, 'Invalid upstream source URL'):
                    self._stage()
                self.assertFalse(self.destination.exists())


if __name__ == '__main__':
    main()
