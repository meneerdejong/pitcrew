import base64
import hashlib
import json
from pathlib import Path
import tempfile
import unittest
import warnings
import zipfile

import stage_expression_templates as templates


class ExpressionTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.packages = self.root / 'packages'
        self.package = self.packages / 'example' / '1.0.0'
        self.package.mkdir(parents=True)
        self.bundle = self.root / 'bundle'
        (self.bundle / 'Licenses').mkdir(parents=True)
        (self.package / 'lib').mkdir()
        (self.package / 'lib' / 'Example.dll').write_bytes(b'library bytes')
        (self.bundle / 'Example.dll').write_bytes(b'library bytes')
        self.nuspec = self.package / 'example.nuspec'
        self.nuspec.write_text('''<package><metadata><id>Example</id><version>1.0.0</version>
          <copyright>Copyright Author</copyright><license type="expression">MIT</license>
          </metadata></package>''')
        (self.package / '.nupkg.metadata').write_text(json.dumps({'contentHash': 'content-hash'}))
        self.deps = self.root / 'app.deps.json'
        self.deps.write_text(json.dumps({'runtimeTarget': {'name': 'linux'}, 'targets': {'linux': {
            'Example/1.0.0': {'runtime': {'lib/Example.dll': {}}}}}, 'libraries': {
                'Example/1.0.0': {'type': 'package', 'path': 'example/1.0.0', 'sha512': 'sha512-content-hash'}}}))
        self.archive = self.package / 'example.1.0.0.nupkg'
        self.make_archive()
        self.destination = self.bundle / 'Licenses' / 'SPDX-Templates'

    def make_archive(self, *, metadata=None, binary=b'library bytes', duplicate=False):
        with warnings.catch_warnings():
            warnings.simplefilter('ignore', UserWarning)
            with zipfile.ZipFile(self.archive, 'w') as source:
                source.writestr('Example.nuspec', metadata if metadata is not None else self.nuspec.read_bytes())
                source.writestr('lib/Example.dll', binary)
                if duplicate:
                    source.writestr('lib/Example.dll', binary)
        self.refresh_archive_hash()

    def refresh_archive_hash(self):
        (self.package / (self.archive.name + '.sha512')).write_text(base64.b64encode(hashlib.sha512(self.archive.read_bytes()).digest()).decode())

    def stage(self, **kwargs):
        return templates.stage(self.deps, self.packages, self.bundle, self.destination, **kwargs)

    def test_stages_template_and_labels_nuspec_as_unverified_metadata(self):
        self.assertEqual(self.stage(), 1)
        index = json.loads((self.destination / 'index.json').read_text())
        self.assertEqual(index['packages'][0]['nuspecLicenseExpression'], 'MIT')
        self.assertEqual(index['packages'][0]['nuspecCopyright'], 'Copyright Author')
        self.assertIn('not the original package licence', index['note'])
        self.assertIn('<copyright holders>', (self.destination / 'MIT.txt').read_text())
        with self.assertRaises(ValueError):
            self.stage()

    def test_missing_copyright_is_left_empty(self):
        self.nuspec.write_text(self.nuspec.read_text().replace('<copyright>Copyright Author</copyright>', ''))
        self.make_archive()
        self.stage()
        self.assertEqual(json.loads((self.destination / 'index.json').read_text())['packages'][0]['nuspecCopyright'], '')

    def test_apache_expression_uses_its_distinct_pinned_template(self):
        self.nuspec.write_text(self.nuspec.read_text().replace('>MIT</license>', '>Apache-2.0</license>'))
        self.make_archive()
        self.stage()
        index = json.loads((self.destination / 'index.json').read_text())
        self.assertEqual(index['templates'][0]['sha256'], templates.TEMPLATES['Apache-2.0'])
        self.assertEqual(index['packages'][0]['nuspecLicenseExpression'], 'Apache-2.0')
        self.assertTrue((self.destination / 'Apache-2.0.txt').is_file())
        self.assertFalse((self.destination / 'MIT.txt').exists())

    def test_bsd_expression_carries_the_exact_pinned_spdx_template(self):
        self.nuspec.write_text(self.nuspec.read_text().replace('>MIT</license>', '>BSD-3-Clause</license>'))
        self.make_archive()
        self.stage()
        index = json.loads((self.destination / 'index.json').read_text())
        self.assertEqual(index['packages'][0]['nuspecLicenseExpression'], 'BSD-3-Clause')
        self.assertEqual(index['templates'][0]['sha256'], templates.TEMPLATES['BSD-3-Clause'])
        self.assertEqual(hashlib.sha256((self.destination / 'BSD-3-Clause.txt').read_bytes()).hexdigest(),
                         templates.TEMPLATES['BSD-3-Clause'])
        self.assertTrue(index['templates'][0]['sourceUrl'].endswith(
            '/' + templates.REVISION + '/text/BSD-3-Clause.txt'))
        self.assertFalse((self.destination / 'MIT.txt').exists())

    def test_refuses_unreviewed_expression(self):
        self.nuspec.write_text(self.nuspec.read_text().replace('>MIT</license>', '>MIT OR Apache-2.0</license>'))
        self.make_archive()
        with self.assertRaisesRegex(ValueError, 'Unsupported expression'):
            self.stage()
        self.assertFalse(self.destination.exists())

    def test_refuses_modified_bundle_asset(self):
        (self.bundle / 'Example.dll').write_bytes(b'altered')
        with self.assertRaises(ValueError):
            self.stage()
        self.assertFalse(self.destination.exists())

    def test_refuses_changed_or_duplicate_archived_assets(self):
        for binary, duplicate in [(b'alt', False), (b'library bytes', True)]:
            with self.subTest(binary=binary, duplicate=duplicate):
                self.make_archive(binary=binary, duplicate=duplicate)
                with self.assertRaisesRegex(ValueError, 'Archived asset differs'):
                    self.stage()
                self.assertFalse(self.destination.exists())

    def test_refuses_archive_nuspec_mismatch(self):
        self.make_archive(metadata=b'<package/>')
        with self.assertRaisesRegex(ValueError, 'Archived NuSpec differs'):
            self.stage()

    def test_refuses_changed_template(self):
        root = self.root / 'templates'
        root.mkdir()
        (root / 'MIT.txt').write_text('changed')
        with self.assertRaisesRegex(ValueError, 'template differs'):
            self.stage(template_root=root)
        self.assertFalse(self.destination.exists())

    def test_refuses_output_outside_bundle_or_symlink_parent(self):
        with self.assertRaisesRegex(ValueError, 'inside the bundle'):
            templates.stage(self.deps, self.packages, self.bundle, self.root / 'outside')
        (self.bundle / 'link').symlink_to(self.root, target_is_directory=True)
        with self.assertRaisesRegex(ValueError, 'parent is missing or linked'):
            templates.stage(self.deps, self.packages, self.bundle, self.bundle / 'link' / 'out')


if __name__ == '__main__':
    unittest.main()
