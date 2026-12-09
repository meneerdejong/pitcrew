import hashlib
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
import warnings
import zipfile

import audit_sqlite_release as audit


class SQLiteReleaseAuditTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.source = self.root / 'source.zip'
        self.official = self.root / 'official.nupkg'
        self.nuget = self.root / 'cache.nupkg'
        self.bundle = self.root / 'bundle'
        self.bundle.mkdir()
        self.sources = {
            audit.SOURCE_FILES[0]: b'#if defined(INTEROP_EXTENSION_FUNCTIONS)\n#include "../contrib/extension-functions.c"\n',
            audit.SOURCE_FILES[1]: b'version',
            audit.SOURCE_FILES[2]: b'int RegisterExtensionFunctions(void);',
        }
        self.files = {next(iter(audit.FILES)): b'managed', list(audit.FILES)[1]: b'native', 'metadata.nuspec': b'metadata'}
        self.write_zip(self.source, self.sources)
        self.write_zip(self.official, self.files)
        self.write_zip(self.nuget, {**self.files, '.signature.p7s': b'not-verified'})
        for entry, path in audit.FILES.items():
            (self.bundle / path).write_bytes(self.files[entry])
        for key, value in {
            'SOURCE_SHA1': hashlib.sha1(self.source.read_bytes()).hexdigest(),
            'SOURCE_SHA256': hashlib.sha256(self.source.read_bytes()).hexdigest(),
            'PACKAGE_SHA1': hashlib.sha1(self.official.read_bytes()).hexdigest(),
            'PACKAGE_SHA256': hashlib.sha256(self.official.read_bytes()).hexdigest(),
        }.items():
            p = patch.object(audit, key, value); p.start(); self.addCleanup(p.stop)
        p = patch.object(audit, 'global_symbols', return_value={'RegisterExtensionFunctions'})
        self.symbols = p.start(); self.addCleanup(p.stop)

    @staticmethod
    def write_zip(path, entries):
        with zipfile.ZipFile(path, 'w') as file:
            for name, content in entries.items(): file.writestr(name, content)

    def run_audit(self):
        return audit.audit(self.source, self.official, self.nuget, self.bundle)

    def test_compares_all_members_and_bundle_and_labels_limits(self):
        result = self.run_audit()
        self.assertEqual(result['comparedArchiveMembers'], 3)
        self.assertTrue(result['nugetOnlySignatureMemberPresent'])
        self.assertIn('not a reproducible source-to-binary build', result['limitations'])
        self.assertIn('independent contributor licence evidence', result['limitations'])

    def test_refuses_changed_official_input(self):
        self.source.write_bytes(b'other')
        with self.assertRaisesRegex(ValueError, 'Official archive differs'):
            self.run_audit()

    def test_refuses_changed_nuget_member(self):
        files = dict(self.files); files['metadata.nuspec'] = b'altered!'
        self.write_zip(self.nuget, files)
        with self.assertRaisesRegex(ValueError, 'archive member'):
            self.run_audit()

    def test_refuses_added_or_missing_nuget_member(self):
        for files in ({**self.files, 'extra': b'x'}, {'metadata.nuspec': b'metadata'}):
            self.write_zip(self.nuget, files)
            with self.subTest(files=list(files)), self.assertRaisesRegex(ValueError, 'member lists differ'):
                self.run_audit()

    def test_refuses_duplicate_nuget_member(self):
        with warnings.catch_warnings():
            warnings.simplefilter('ignore', UserWarning)
            with zipfile.ZipFile(self.nuget, 'a') as file:
                file.writestr('metadata.nuspec', b'metadata')
        with self.assertRaisesRegex(ValueError, 'Duplicate'):
            self.run_audit()

    def test_refuses_changed_bundle_or_missing_symbol(self):
        (self.bundle / 'SQLite.Interop.dll').write_bytes(b'alt')
        with self.assertRaisesRegex(ValueError, 'Bundled SQLite binary differs'):
            self.run_audit()
        (self.bundle / 'SQLite.Interop.dll').write_bytes(b'native')
        self.symbols.return_value = set()
        with self.assertRaisesRegex(ValueError, 'registration symbol absent'):
            self.run_audit()

    def test_refuses_source_without_guard(self):
        self.sources[audit.SOURCE_FILES[0]] = b'unrelated'
        self.write_zip(self.source, self.sources)
        with patch.object(audit, 'SOURCE_SHA1', hashlib.sha1(self.source.read_bytes()).hexdigest()), \
             patch.object(audit, 'SOURCE_SHA256', hashlib.sha256(self.source.read_bytes()).hexdigest()):
            with self.assertRaisesRegex(ValueError, 'guarded extension relationship'):
                self.run_audit()


if __name__ == '__main__':
    unittest.main()
