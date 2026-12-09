import base64
import hashlib
import io
import json
from pathlib import Path
import stat
import tarfile
import tempfile
import unittest
import warnings
import zipfile

import inventory
import stage_file_licenses


class InventoryTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.packages = self.root / 'packages'
        self.package = self.packages / 'example' / '1.0.0'
        self.package.mkdir(parents=True)
        self.bundle = self.root / 'bundle'
        self.bundle.mkdir()
        (self.bundle / 'Licenses').mkdir()
        (self.package / 'example.nuspec').write_text('''<package xmlns="urn:test"><metadata>
          <id>Example</id><version>1.0.0</version><authors>Author</authors>
          <copyright>Copyright Author</copyright><license type="file">LICENSE</license>
          </metadata></package>''')
        (self.package / 'LICENSE').write_text('actual licence text')
        (self.package / 'lib').mkdir()
        (self.package / 'lib' / 'Example.dll').write_bytes(b'library bytes')
        (self.bundle / 'Example.dll').write_bytes(b'library bytes')
        archive = self.package / 'example.1.0.0.nupkg'
        with zipfile.ZipFile(archive, 'w') as package:
            package.writestr('Example.nuspec', (self.package / 'example.nuspec').read_bytes())
            package.writestr('LICENSE', b'actual licence text')
        (self.package / (archive.name + '.sha512')).write_text(base64.b64encode(hashlib.sha512(archive.read_bytes()).digest()).decode())
        # Content hash and archive hash intentionally differ: a signed package
        # hashes differently from its unsigned contents.
        (self.package / '.nupkg.metadata').write_text(json.dumps({'contentHash': 'content-hash'}))
        self.deps = self.root / 'app.deps.json'
        self.deps.write_text(json.dumps({'runtimeTarget': {'name': 'linux'}, 'targets': {'linux': {
            'Example/1.0.0': {'runtime': {'lib/Example.dll': {}}},
            'runtimepack/1.0': {'runtime': {'system.dll': {}}}}}, 'libraries': {
                'Example/1.0.0': {'type': 'package', 'path': 'example/1.0.0', 'sha512': 'sha512-content-hash'},
                'runtimepack/1.0': {'type': 'runtimepack'}}}))

    def run_inventory(self):
        return inventory.inventory(self.deps, self.packages, self.bundle)['packages'][0]

    def test_namespaced_licence_and_real_bundled_bytes(self):
        item = self.run_inventory()
        self.assertEqual(item['metadata']['licenseType'], 'file')
        self.assertEqual(item['metadata']['copyright'], 'Copyright Author')
        self.assertEqual(item['metadata']['licenseFileSha256'], hashlib.sha256(b'actual licence text').hexdigest())
        self.assertEqual(item['shippedAssets'][0]['bundlePaths'], ['Example.dll'])
        self.assertTrue(item['contentHashMatchesLocalMetadata'])
        self.assertTrue(item['archiveHashMatchesLocalCache'])

    def test_different_output_bytes_are_unresolved(self):
        (self.bundle / 'Example.dll').write_bytes(b'other')
        item = self.run_inventory()
        self.assertEqual(item['shippedAssets'], [])
        self.assertEqual(item['unresolvedAssets'][0]['reason'], 'no byte-identical bundle file')

    def test_local_metadata_and_archive_mismatches_are_distinct(self):
        (self.package / '.nupkg.metadata').write_text(json.dumps({'contentHash': 'changed'}))
        (self.package / 'example.1.0.0.nupkg').write_bytes(b'changed')
        item = self.run_inventory()
        self.assertFalse(item['contentHashMatchesLocalMetadata'])
        self.assertFalse(item['archiveHashMatchesLocalCache'])

    def test_refuses_path_traversal_and_escaping_links(self):
        with self.assertRaises(ValueError):
            inventory.within(self.package, '../outside')
        (self.package / 'link').symlink_to(self.root, target_is_directory=True)
        with self.assertRaises(ValueError):
            inventory.within(self.package, 'link/outside')

    def test_missing_nuspec_is_reported(self):
        (self.package / 'example.nuspec').unlink()
        self.assertEqual(self.run_inventory()['metadata']['error'], 'missing or ambiguous nuspec')

    def test_feed_credentials_and_queries_do_not_enter_reports(self):
        (self.package / '.nupkg.metadata').write_text(json.dumps({
            'contentHash': 'content-hash', 'source': 'https://user:secret@packages.example:8443/feed?token=secret#fragment'}))
        item = self.run_inventory()
        self.assertEqual(item['cachedSourceOrigin'], 'https://packages.example:8443')
        self.assertNotIn('secret', json.dumps(item))
        self.assertEqual(inventory.public_url('https://user:secret@example.org/license?key=secret#fragment'), 'https://example.org/license')
        self.assertEqual(inventory.public_url('/home/person/private-feed', origin_only=True), '')
        self.assertEqual(inventory.public_url(None, origin_only=True), '')

    def test_archive_stream_checks_bytes_and_duplicate_names(self):
        archive = self.root / 'candidate.tar.gz'
        report = inventory.inventory(self.deps, self.packages, self.bundle)
        with tarfile.open(archive, 'w:gz') as tar:
            def add(name, contents):
                entry = tarfile.TarInfo(name)
                entry.size = len(contents)
                tar.addfile(entry, io.BytesIO(contents))
            add('PitCrew/app.deps.json', self.deps.read_bytes())
            add('PitCrew/Example.dll', b'library bytes')
            add('PitCrew/Example.dll', b'unexpected duplicate')
        checked = inventory.verify_archive(archive, report, self.deps.name)
        self.assertEqual(checked['matched'], 2)
        self.assertEqual(checked['missing'], [])
        self.assertEqual(checked['duplicates'], ['PitCrew/Example.dll'])

    def test_stages_the_package_declared_license_without_overwriting(self):
        destination = self.bundle / 'Licenses' / 'NuGet'
        self.assertEqual(stage_file_licenses.stage(self.deps, self.packages, self.bundle, destination), 1)
        self.assertEqual((destination / 'Example' / '1.0.0' / 'LICENSE').read_bytes(), b'actual licence text')
        with self.assertRaises(ValueError):
            stage_file_licenses.stage(self.deps, self.packages, self.bundle, destination)

    def test_expression_package_root_licence_is_copied_and_labelled(self):
        nuspec = self.package / 'example.nuspec'
        nuspec.write_text(nuspec.read_text().replace('type="file">LICENSE', 'type="expression">MIT'))
        archive = self.package / 'example.1.0.0.nupkg'
        with zipfile.ZipFile(archive, 'w') as package:
            package.writestr('Example.nuspec', nuspec.read_bytes())
            package.writestr('LICENSE', b'actual licence text')
        (self.package / (archive.name + '.sha512')).write_text(base64.b64encode(hashlib.sha512(archive.read_bytes()).digest()).decode())
        destination = self.bundle / 'Licenses' / 'NuGet'
        self.assertEqual(stage_file_licenses.stage(self.deps, self.packages, self.bundle, destination), 1)
        index = json.loads((destination / 'index.json').read_text())
        self.assertEqual(index['files'][0]['selection'], 'root-file-with-expression')
        self.assertEqual(index['files'][0]['nuspecLicense'], 'MIT')

    def test_expression_package_with_ambiguous_root_licences_is_refused(self):
        nuspec = self.package / 'example.nuspec'
        nuspec.write_text(nuspec.read_text().replace('type="file">LICENSE', 'type="expression">MIT'))
        archive = self.package / 'example.1.0.0.nupkg'
        with zipfile.ZipFile(archive, 'w') as package:
            package.writestr('Example.nuspec', nuspec.read_bytes())
            package.writestr('LICENSE', b'actual licence text')
            package.writestr('LICENSE.md', b'other text')
        (self.package / (archive.name + '.sha512')).write_text(base64.b64encode(hashlib.sha512(archive.read_bytes()).digest()).decode())
        with self.assertRaisesRegex(ValueError, 'Ambiguous root'):
            stage_file_licenses.stage(self.deps, self.packages, self.bundle, self.bundle / 'Licenses' / 'NuGet')
        self.assertFalse((self.bundle / 'Licenses' / 'NuGet').exists())

    def test_refuses_mismatched_cached_licence_before_creating_output(self):
        (self.package / 'LICENSE').write_text('changed')
        destination = self.bundle / 'Licenses' / 'NuGet'
        with self.assertRaises(ValueError):
            stage_file_licenses.stage(self.deps, self.packages, self.bundle, destination)
        self.assertFalse(destination.exists())

    def test_refuses_duplicate_licence_entries(self):
        archive = self.package / 'example.1.0.0.nupkg'
        with warnings.catch_warnings():
            warnings.simplefilter('ignore', UserWarning)
            with zipfile.ZipFile(archive, 'a') as package:
                package.writestr('LICENSE', b'different licence')
        (self.package / (archive.name + '.sha512')).write_text(base64.b64encode(hashlib.sha512(archive.read_bytes()).digest()).decode())
        destination = self.bundle / 'Licenses' / 'NuGet'
        with self.assertRaises(ValueError):
            stage_file_licenses.stage(self.deps, self.packages, self.bundle, destination)
        self.assertFalse(destination.exists())

    def test_missing_nuspec_for_another_shipped_package_stops_staging(self):
        other = self.packages / 'absent' / '1.0.0' / 'lib'
        other.mkdir(parents=True)
        (other / 'Absent.dll').write_bytes(b'other library')
        (self.bundle / 'Absent.dll').write_bytes(b'other library')
        doc = json.loads(self.deps.read_text())
        doc['targets']['linux']['Absent/1.0.0'] = {'runtime': {'lib/Absent.dll': {}}}
        doc['libraries']['Absent/1.0.0'] = {'type': 'package', 'path': 'absent/1.0.0'}
        self.deps.write_text(json.dumps(doc))
        destination = self.bundle / 'Licenses' / 'NuGet'
        with self.assertRaises(ValueError):
            stage_file_licenses.stage(self.deps, self.packages, self.bundle, destination)
        self.assertFalse(destination.exists())

    def test_expression_package_with_invalid_cache_is_not_silently_skipped(self):
        other = self.packages / 'other' / '1.0.0'
        (other / 'lib').mkdir(parents=True)
        (other / 'other.nuspec').write_text('<package><metadata><id>Other</id><version>1.0.0</version><license type="expression">MIT</license></metadata></package>')
        (other / 'lib' / 'Other.dll').write_bytes(b'other library')
        (self.bundle / 'Other.dll').write_bytes(b'other library')
        (other / '.nupkg.metadata').write_text(json.dumps({'contentHash': 'wrong'}))
        doc = json.loads(self.deps.read_text())
        doc['targets']['linux']['Other/1.0.0'] = {'runtime': {'lib/Other.dll': {}}}
        doc['libraries']['Other/1.0.0'] = {'type': 'package', 'path': 'other/1.0.0', 'sha512': 'sha512-expected'}
        self.deps.write_text(json.dumps(doc))
        with self.assertRaisesRegex(ValueError, 'cache does not match'):
            stage_file_licenses.stage(self.deps, self.packages, self.bundle, self.bundle / 'Licenses' / 'NuGet')

    def test_changed_expression_without_root_license_cannot_hide_declared_file(self):
        other = self.packages / 'other' / '1.0.0'
        (other / 'lib').mkdir(parents=True)
        (other / 'lib' / 'Other.dll').write_bytes(b'other library')
        (self.bundle / 'Other.dll').write_bytes(b'other library')
        original = b'<package><metadata><id>Other</id><version>1.0.0</version><license type="file">legal/COPYING</license></metadata></package>'
        (other / 'other.nuspec').write_bytes(original.replace(b'type="file">legal/COPYING', b'type="expression">MIT'))
        archive = other / 'other.1.0.0.nupkg'
        with zipfile.ZipFile(archive, 'w') as package:
            package.writestr('Other.nuspec', original)
            package.writestr('legal/COPYING', b'license')
        (other / (archive.name + '.sha512')).write_text(base64.b64encode(hashlib.sha512(archive.read_bytes()).digest()).decode())
        (other / '.nupkg.metadata').write_text(json.dumps({'contentHash': 'other-hash'}))
        doc = json.loads(self.deps.read_text())
        doc['targets']['linux']['Other/1.0.0'] = {'runtime': {'lib/Other.dll': {}}}
        doc['libraries']['Other/1.0.0'] = {'type': 'package', 'path': 'other/1.0.0', 'sha512': 'sha512-other-hash'}
        self.deps.write_text(json.dumps(doc))
        with self.assertRaisesRegex(ValueError, 'metadata differs'):
            stage_file_licenses.stage(self.deps, self.packages, self.bundle, self.bundle / 'Licenses' / 'NuGet')

    def test_zip_symlink_cannot_be_mistaken_for_a_licence_or_nuspec(self):
        archive = self.package / 'example.1.0.0.nupkg'
        nuspec = (self.package / 'example.nuspec').read_bytes()
        for linked in ('LICENSE', 'Example.nuspec'):
            with self.subTest(linked=linked):
                with zipfile.ZipFile(archive, 'w') as package:
                    for name, content in [('Example.nuspec', nuspec), ('LICENSE', b'actual licence text')]:
                        info = zipfile.ZipInfo(name)
                        if name == linked:
                            info.create_system = 3
                            info.external_attr = (stat.S_IFLNK | 0o777) << 16
                        package.writestr(info, content)
                (self.package / (archive.name + '.sha512')).write_text(base64.b64encode(hashlib.sha512(archive.read_bytes()).digest()).decode())
                with self.assertRaises(ValueError):
                    stage_file_licenses.stage(self.deps, self.packages, self.bundle, self.bundle / 'Licenses' / 'NuGet')
                self.assertFalse((self.bundle / 'Licenses' / 'NuGet').exists())

    def test_linked_nuspec_cannot_escape_cache_or_be_staged(self):
        external = self.root / 'foreign.nuspec'
        external.write_text((self.package / 'example.nuspec').read_text())
        (self.package / 'example.nuspec').unlink()
        (self.package / 'example.nuspec').symlink_to(external)
        self.assertIn('error', self.run_inventory()['metadata'])
        destination = self.bundle / 'Licenses' / 'NuGet'
        with self.assertRaises(ValueError):
            stage_file_licenses.stage(self.deps, self.packages, self.bundle, destination)
        self.assertFalse(destination.exists())

    def test_linked_package_archive_is_not_a_cache_match(self):
        archive = self.package / 'example.1.0.0.nupkg'
        external = self.root / 'foreign.nupkg'
        external.write_bytes(archive.read_bytes())
        archive.unlink()
        archive.symlink_to(external)
        self.assertIsNone(self.run_inventory()['archiveHashMatchesLocalCache'])
        with self.assertRaises(ValueError):
            stage_file_licenses.stage(self.deps, self.packages, self.bundle, self.bundle / 'Licenses' / 'NuGet')

    def test_linked_destination_parent_is_refused(self):
        external = self.root / 'outside'
        external.mkdir()
        (self.bundle / 'Licenses').rmdir()
        (self.bundle / 'Licenses').symlink_to(external, target_is_directory=True)
        with self.assertRaises(ValueError):
            stage_file_licenses.stage(self.deps, self.packages, self.bundle, self.bundle / 'Licenses' / 'NuGet')
        self.assertEqual(list(external.iterdir()), [])

    def test_destination_outside_bundle_is_refused(self):
        with self.assertRaises(ValueError):
            stage_file_licenses.stage(self.deps, self.packages, self.bundle, self.root / 'elsewhere')
        self.assertFalse((self.root / 'elsewhere').exists())

    def test_changed_extracted_nuspec_is_not_trusted(self):
        archive = self.package / 'example.1.0.0.nupkg'
        # The archive still declares LICENSE. A locally changed NuSpec must not
        # cause a different archive member to be advertised as that licence.
        with zipfile.ZipFile(archive, 'a') as package:
            package.writestr('README', b'not a licence')
        (self.package / (archive.name + '.sha512')).write_text(base64.b64encode(hashlib.sha512(archive.read_bytes()).digest()).decode())
        (self.package / 'README').write_bytes(b'not a licence')
        nuspec = self.package / 'example.nuspec'
        nuspec.write_text(nuspec.read_text().replace('>LICENSE<', '>README<'))
        destination = self.bundle / 'Licenses' / 'NuGet'
        with self.assertRaisesRegex(ValueError, 'metadata differs'):
            stage_file_licenses.stage(self.deps, self.packages, self.bundle, destination)
        self.assertFalse(destination.exists())


if __name__ == '__main__':
    unittest.main()
