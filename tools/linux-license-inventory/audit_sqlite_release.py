#!/usr/bin/env python3
"""Read-only SQLite 1.0.118 release/source/bundle comparison; not licence clearance.

Inputs are local archives and bundle files. No network access, extraction or
native library execution. SHA-1 is checked against the historical upstream
release page; SHA-256 additionally pins the exact locally reviewed archives.
"""
import argparse
import hashlib
import json
from pathlib import Path
import subprocess
import zipfile

RELEASE_URL = 'https://system.data.sqlite.org/home/doc/0eae450ee3/www/downloads.wiki'
SOURCE_SHA1 = 'b71cac78af1916602a3da81dda27ce3a6e77810b'
SOURCE_SHA256 = 'bb599fa265088abb8a7d4af6218cae97df8b9c8ed6f04fb940a5d564920ee6a1'
PACKAGE_SHA1 = '5493bfeb10d47bceb13396d5398a487fe92c9816'
PACKAGE_SHA256 = '16ddeb8ba08df824f7b03145defda88b8b05f3dd558231f04ec81142582b33a5'
FILES = {
    'lib/netstandard2.1/System.Data.SQLite.dll': 'System.Data.SQLite.dll',
    'runtimes/linux-x64/native/SQLite.Interop.dll': 'SQLite.Interop.dll',
}
SOURCE_FILES = (
    'SQLite.Interop/src/generic/interop.c',
    'SQLite.Interop/src/generic/interop.h',
    'SQLite.Interop/src/contrib/extension-functions.c',
)


def file_digest(path, algorithm='sha256'):
    result = hashlib.new(algorithm)
    with Path(path).open('rb') as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b''):
            result.update(chunk)
    return result.hexdigest()


def members(archive):
    result = {}
    for entry in archive.infolist():
        if entry.is_dir():
            continue
        if entry.filename in result or entry.file_size > 256 * 1024 * 1024:
            raise ValueError('Duplicate or oversized ZIP member')
        result[entry.filename] = entry
    return result


def member_digest(archive, entry):
    result = hashlib.sha256()
    with archive.open(entry) as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b''):
            result.update(chunk)
    return result.hexdigest()


def global_symbols(binary):
    probe = subprocess.run(['nm', '-D', '--defined-only', str(binary)], capture_output=True,
                           text=True, check=True, timeout=20)
    return {row.split()[-1] for row in probe.stdout.splitlines() if len(row.split()) >= 3}


def audit(source_path, official_path, nuget_path, bundle):
    for path, sha1, sha256 in ((source_path, SOURCE_SHA1, SOURCE_SHA256),
                                (official_path, PACKAGE_SHA1, PACKAGE_SHA256)):
        if file_digest(path, 'sha1') != sha1 or file_digest(path) != sha256:
            raise ValueError('Official archive differs from the reviewed release: ' + Path(path).name)
    with zipfile.ZipFile(source_path) as source, zipfile.ZipFile(official_path) as official, zipfile.ZipFile(nuget_path) as nuget:
        src, upstream, cache = members(source), members(official), members(nuget)
        if set(upstream) != set(cache) - {'.signature.p7s'} or not set(FILES).issubset(upstream):
            raise ValueError('NuGet and upstream member lists differ')
        source_hashes = {name: member_digest(source, src[name]) for name in SOURCE_FILES}
        interop = source.read(src[SOURCE_FILES[0]])
        extension = source.read(src[SOURCE_FILES[2]])
        if b'#if defined(INTEROP_EXTENSION_FUNCTIONS)' not in interop or b'#include "../contrib/extension-functions.c"' not in interop or b'RegisterExtensionFunctions' not in extension:
            raise ValueError('Source no longer has the expected guarded extension relationship')
        compared = {}
        for name, entry in upstream.items():
            if entry.file_size != cache[name].file_size:
                raise ValueError('NuGet archive member length differs: ' + name)
            a, b = member_digest(official, entry), member_digest(nuget, cache[name])
            if a != b:
                raise ValueError('NuGet archive member bytes differ: ' + name)
            compared[name] = a
        for name, output in FILES.items():
            path = Path(bundle) / output
            if path.is_symlink() or not path.is_file() or file_digest(path) != compared[name]:
                raise ValueError('Bundled SQLite binary differs: ' + output)
        symbols = global_symbols(Path(bundle) / 'SQLite.Interop.dll')
        if 'RegisterExtensionFunctions' not in symbols:
            raise ValueError('Expected extension registration symbol absent')
        return {
            'schema': 1, 'releasePage': RELEASE_URL,
            'officialSourceSha1': SOURCE_SHA1, 'officialSourceSha256': SOURCE_SHA256,
            'officialPackageSha1': PACKAGE_SHA1, 'officialPackageSha256': PACKAGE_SHA256,
            'nugetArchiveSha256': file_digest(nuget_path),
            'nugetOnlySignatureMemberPresent': '.signature.p7s' in cache,
            'comparedArchiveMembers': len(compared), 'bundleFiles': {v: compared[k] for k, v in FILES.items()},
            'sourceFiles': source_hashes, 'nativeExport': 'RegisterExtensionFunctions',
            'limitations': 'Matching packages and exported symbols are not a reproducible source-to-binary build, cryptographic NuGet signature verification, independent contributor licence evidence, or release clearance.'
        }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--source-archive', required=True, type=Path)
    parser.add_argument('--official-package', required=True, type=Path)
    parser.add_argument('--nuget-package', required=True, type=Path)
    parser.add_argument('--bundle', required=True, type=Path)
    args = parser.parse_args()
    try:
        print(json.dumps(audit(args.source_archive, args.official_package, args.nuget_package, args.bundle), indent=2))
    except (OSError, ValueError, KeyError, zipfile.BadZipFile, subprocess.SubprocessError) as error:
        parser.exit(1, f'Cannot audit SQLite release: {error}\n')


if __name__ == '__main__':
    main()
