import base64
import hashlib
import json
from pathlib import Path
import stat
import tempfile
import unittest
import zipfile

import stage_runtime_notices as runtime


class RuntimeNoticeTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        root = Path(self.temp.name)
        self.bundle = root / 'bundle'; self.bundle.mkdir()
        (self.bundle / 'Licenses').mkdir()
        self.packages = root / 'packages'
        self.version = '10.0.14'
        self.pack = self.packages / runtime.PACKAGE.lower() / self.version
        self.pack.mkdir(parents=True)
        self.dest = self.bundle / 'Licenses' / 'DotNetRuntime'
        self.config = self.bundle / 'PitCrew.Linux.runtimeconfig.json'
        self.deps = self.bundle / 'PitCrew.Linux.deps.json'
        self.archive = self.pack / (runtime.PACKAGE.lower() + '.' + self.version + '.nupkg')
        self.spec_name = runtime.PACKAGE.lower() + '.nuspec'
        self.spec = ('<package><metadata><id>' + runtime.PACKAGE + '</id><version>' + self.version + '</version></metadata></package>').encode()
        self.config_data = {'runtimeOptions': {'tfm': 'net10.0', 'includedFrameworks': [{'name': 'Microsoft.NETCore.App', 'version': self.version}]}}
        self.identity = runtime.PREFIX + self.version
        self.assets = {'runtime': {'System.Private.CoreLib.dll': {}, 'System.Buffers.dll': {}}, 'native': {'libcoreclr.so': {}, 'libhostpolicy.so': {}}}
        self.deps_data = {'runtimeTarget': {'name': runtime.TARGET}, 'libraries': {self.identity: {'type': 'runtimepack'}},
                          'targets': {runtime.TARGET: {self.identity: self.assets}}}
        self.contents = {runtime.PACKAGE + '.nuspec': self.spec, 'LICENSE.TXT': b'fixture licence',
                         'THIRD-PARTY-NOTICES.TXT': b'fixture notices'}
        for kind, items in self.assets.items():
            for name in items:
                prefix = 'runtimes/linux-x64/lib/net10.0/' if kind == 'runtime' else 'runtimes/linux-x64/native/'
                self.contents[prefix + name] = ('fixture ' + name).encode()
                (self.bundle / name).write_bytes(self.contents[prefix + name])
        for name, content in self.contents.items():
            local_name = self.spec_name if name.endswith('.nuspec') else name
            path = self.pack / local_name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(content)
        self.write_manifests()
        self.write_archive()

    def tearDown(self):
        self.temp.cleanup()

    def write_manifests(self):
        self.config.write_text(json.dumps(self.config_data), encoding='utf-8')
        self.deps.write_text(json.dumps(self.deps_data), encoding='utf-8')

    def write_archive(self, *, duplicate=None, special=None):
        with zipfile.ZipFile(self.archive, 'w') as archive:
            for name, content in self.contents.items():
                if name == special:
                    entry = zipfile.ZipInfo(name); entry.create_system = 3
                    entry.external_attr = (stat.S_IFLNK | 0o777) << 16
                    archive.writestr(entry, content)
                else:
                    archive.writestr(name, content)
            if duplicate:
                archive.writestr(duplicate, self.contents[duplicate])
        (self.pack / (self.archive.name + '.sha512')).write_text(base64.b64encode(hashlib.sha512(self.archive.read_bytes()).digest()).decode())

    def run_stage(self):
        return runtime.stage(self.config, self.deps, self.packages, self.bundle, self.dest)

    def test_copies_original_notices_only_after_all_asset_checks(self):
        self.assertEqual(self.run_stage(), 4)
        index = json.loads((self.dest / 'index.json').read_text())
        self.assertEqual(index['version'], self.version)
        self.assertEqual(len(index['assets']), 4)
        for item in index['notices']:
            self.assertEqual(hashlib.sha256((self.dest / item['name']).read_bytes()).hexdigest(), item['sha256'])
            self.assertEqual((self.dest / item['name']).read_bytes(), self.contents[item['name']])

    def test_mismatched_runtime_versions_fail_before_staging(self):
        self.config_data['runtimeOptions']['includedFrameworks'][0]['version'] = '10.0.13'
        self.write_manifests()
        with self.assertRaises(ValueError): self.run_stage()
        self.assertFalse(self.dest.exists())

    def test_duplicate_json_and_duplicate_runtimepack_fail(self):
        self.config.write_text('{"runtimeOptions":{},"runtimeOptions":{}}')
        with self.assertRaises(ValueError): self.run_stage()
        self.write_manifests()
        self.deps_data['libraries'][runtime.PREFIX + '10.0.13'] = {'type': 'runtimepack'}
        self.write_manifests()
        with self.assertRaises(ValueError): self.run_stage()
        self.assertFalse(self.dest.exists())

    def test_changed_bundle_or_cache_asset_fails(self):
        (self.bundle / 'libcoreclr.so').write_bytes(b'changed')
        with self.assertRaises(ValueError): self.run_stage()
        (self.bundle / 'libcoreclr.so').write_bytes(self.contents['runtimes/linux-x64/native/libcoreclr.so'])
        (self.pack / 'runtimes/linux-x64/native/libcoreclr.so').write_bytes(b'changed')
        with self.assertRaises(ValueError): self.run_stage()
        self.assertFalse(self.dest.exists())

    def test_changed_archive_asset_and_notice_are_detected_even_with_updated_cache_hash(self):
        name = 'runtimes/linux-x64/native/libcoreclr.so'
        original = self.contents[name]; self.contents[name] = b'other'; self.write_archive()
        with self.assertRaises(ValueError): self.run_stage()
        self.contents[name] = original; self.contents['LICENSE.TXT'] = b'other'; self.write_archive()
        with self.assertRaises(ValueError): self.run_stage()
        self.assertFalse(self.dest.exists())

    def test_duplicate_or_linked_zip_member_is_refused(self):
        self.write_archive(duplicate='LICENSE.TXT')
        with self.assertRaises(ValueError): self.run_stage()
        self.write_archive(special='THIRD-PARTY-NOTICES.TXT')
        with self.assertRaises(ValueError): self.run_stage()
        self.write_archive(special='runtimes/linux-x64/native/libcoreclr.so')
        with self.assertRaises(ValueError): self.run_stage()
        self.assertFalse(self.dest.exists())

    def test_missing_core_anchor_and_unsafe_asset_name_are_refused(self):
        self.assets['native'].pop('libhostpolicy.so'); self.write_manifests()
        with self.assertRaises(ValueError): self.run_stage()
        self.assets['native']['../escape'] = {}; self.write_manifests()
        with self.assertRaises(ValueError): self.run_stage()
        self.assertFalse(self.dest.exists())

    def test_undeclared_noncore_runtime_asset_fails_even_when_still_bundled(self):
        self.assets['runtime'].pop('System.Buffers.dll'); self.write_manifests()
        with self.assertRaises(ValueError): self.run_stage()
        self.assertFalse(self.dest.exists())

    def test_symlinked_cache_or_destination_is_refused_without_overwrite(self):
        notice = self.pack / 'LICENSE.TXT'; notice.unlink(); notice.symlink_to(self.pack / 'THIRD-PARTY-NOTICES.TXT')
        with self.assertRaises(ValueError): self.run_stage()
        notice.unlink(); notice.write_bytes(self.contents['LICENSE.TXT'])
        self.dest.symlink_to(self.bundle / 'Licenses')
        with self.assertRaises(ValueError): self.run_stage()
        self.assertTrue(self.dest.is_symlink())

    def test_foreign_or_linked_manifest_is_refused(self):
        foreign = self.bundle.parent / 'foreign.json'; foreign.write_bytes(self.config.read_bytes())
        with self.assertRaises(ValueError): runtime.stage(foreign, self.deps, self.packages, self.bundle, self.dest)
        self.config.unlink(); self.config.symlink_to(foreign)
        with self.assertRaises(ValueError): self.run_stage()
        self.assertFalse(self.dest.exists())

    def test_linked_cache_version_directory_inside_root_is_refused(self):
        renamed = self.pack.with_name('real-version'); self.pack.rename(renamed)
        self.pack.symlink_to(renamed, target_is_directory=True)
        with self.assertRaises(ValueError): self.run_stage()
        self.assertFalse(self.dest.exists())

    def test_oversized_hash_metadata_and_nuspec_are_refused(self):
        sha = self.pack / (self.archive.name + '.sha512'); original = sha.read_bytes()
        sha.write_bytes(b'a' * 257)
        with self.assertRaises(ValueError): self.run_stage()
        sha.write_bytes(original)
        (self.pack / self.spec_name).write_bytes(b'a' * (1024 * 1024 + 1))
        with self.assertRaises(ValueError): self.run_stage()
        self.assertFalse(self.dest.exists())


if __name__ == '__main__':
    unittest.main()
