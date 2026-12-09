#!/usr/bin/env python3
"""Copy .NET runtime-pack notices into a local test bundle after consistency checks.

The NuGet cache and its hashes are local evidence, not independent origin or
signature verification. The apphost, native transitives and other dependencies
remain outside this check.
"""
import argparse
import base64
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import xml.etree.ElementTree as ET
import zipfile

from inventory import digest, regular_within, within

PACKAGE = 'Microsoft.NETCore.App.Runtime.linux-x64'
PREFIX = 'runtimepack.' + PACKAGE + '/'
TARGET = '.NETCoreApp,Version=v10.0/linux-x64'
NOTICE_NAMES = ('LICENSE.TXT', 'THIRD-PARTY-NOTICES.TXT')
VERSION = re.compile(r'\A10\.0\.(0|[1-9][0-9]{0,8})\Z')
NAME = re.compile(r'\A[A-Za-z0-9_.+-]+\Z')
MAX_RUNTIME_ASSET = 256 * 1024 * 1024


def unique(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError('Duplicate JSON property')
        result[key] = value
    return result


def read_json(path):
    if path.stat().st_size > 16 * 1024 * 1024:
        raise ValueError('Runtime manifest exceeds size limit')
    return json.loads(path.read_text(encoding='utf-8'), object_pairs_hook=unique)


def zip_regular(entry, maximum):
    kind = stat.S_IFMT(entry.external_attr >> 16) if entry.create_system == 3 else 0
    return not entry.is_dir() and 0 < entry.file_size <= maximum and kind in (0, stat.S_IFREG)


def zip_hash(archive, entry):
    value = hashlib.sha256()
    with archive.open(entry) as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b''):
            value.update(block)
    return value.digest()


def reject_linked_ancestors(path):
    current = Path(os.path.abspath(path))
    while True:
        if current.is_symlink():
            raise ValueError('Linked runtime-pack directory')
        if current.parent == current:
            return
        current = current.parent


def stage(runtimeconfig, deps, package_root, bundle, destination):
    bundle, package_root = Path(bundle).resolve(strict=True), Path(package_root)
    destination = Path(os.path.abspath(destination))
    try:
        relative = destination.relative_to(bundle)
    except ValueError as error:
        raise ValueError('Runtime notice destination must be inside the bundle') from error
    if not relative.parts:
        raise ValueError('Runtime notice destination must be a new directory')
    parent = bundle
    for part in relative.parts[:-1]:
        parent = parent / part
        if parent.is_symlink() or not parent.is_dir():
            raise ValueError('Runtime notice destination parent is missing or linked')
    if destination.exists() or destination.is_symlink():
        raise ValueError('Runtime notice destination already exists')

    runtimeconfig, deps = Path(os.path.abspath(runtimeconfig)), Path(os.path.abspath(deps))
    if runtimeconfig != bundle / 'PitCrew.Linux.runtimeconfig.json' or deps != bundle / 'PitCrew.Linux.deps.json':
        raise ValueError('Runtime manifests must be the bundle manifests')
    runtimeconfig = regular_within(bundle, runtimeconfig.name)
    deps = regular_within(bundle, deps.name)
    config = read_json(runtimeconfig)
    if config['runtimeOptions'].get('tfm') != 'net10.0':
        raise ValueError('Unexpected runtime framework')
    frameworks = config['runtimeOptions']['includedFrameworks']
    selected = [item for item in frameworks if isinstance(item, dict) and item.get('name') == 'Microsoft.NETCore.App']
    if len(selected) != 1 or not isinstance(selected[0].get('version'), str) or not VERSION.fullmatch(selected[0]['version']):
        raise ValueError('Missing or ambiguous .NET 10 runtime version')
    version = selected[0]['version']
    data = read_json(deps)
    if data['runtimeTarget']['name'] != TARGET:
        raise ValueError('Unexpected runtime target')
    matches = [name for name in data['libraries'] if name.startswith(PREFIX)]
    identity = PREFIX + version
    if matches != [identity] or data['libraries'][identity].get('type') != 'runtimepack':
        raise ValueError('Runtime configuration and runtime pack differ')
    assets = data['targets'][TARGET][identity]
    if set(assets) != {'runtime', 'native'} or not all(isinstance(assets[k], dict) and assets[k] for k in assets) or sum(len(v) for v in assets.values()) > 4096:
        raise ValueError('Incomplete runtime-pack assets')

    directory = package_root / PACKAGE.lower() / version
    reject_linked_ancestors(directory)
    directory = within(package_root, PACKAGE.lower() + '/' + version)
    archive_name = PACKAGE.lower() + '.' + version + '.nupkg'
    archive_path = regular_within(directory, archive_name)
    sha_file = regular_within(directory, archive_name + '.sha512')
    if sha_file.stat().st_size > 256:
        raise ValueError('Runtime-pack SHA-512 metadata exceeds size limit')
    sha512 = sha_file.read_text(encoding='ascii').strip()
    if sha512 != base64.b64encode(digest(archive_path, 'sha512')).decode('ascii'):
        raise ValueError('Runtime-pack archive does not match its local SHA-512')
    nuspec = regular_within(directory, PACKAGE.lower() + '.nuspec')
    if nuspec.stat().st_size > 1024 * 1024:
        raise ValueError('Runtime-pack NuSpec exceeds size limit')
    root = ET.parse(nuspec).getroot()
    ns = root.tag.partition('}')[0] + '}' if root.tag.startswith('{') else ''
    item = root.find(ns + 'metadata')
    if item is None or item.findtext(ns + 'id') != PACKAGE or item.findtext(ns + 'version') != version:
        raise ValueError('Runtime-pack NuSpec identity differs')

    notice_bytes = {}
    checked = []
    with zipfile.ZipFile(archive_path) as archive:
        entries = {}
        for entry in archive.infolist():
            entries.setdefault(entry.filename, []).append(entry)

        def member(name, maximum):
            found = entries.get(name, [])
            if len(found) != 1 or not zip_regular(found[0], maximum):
                raise ValueError('Missing, duplicate or invalid runtime-pack entry: ' + name)
            return found[0]

        specs = [entry for entry in archive.infolist() if entry.filename.lower() == PACKAGE.lower() + '.nuspec']
        if len(specs) != 1 or not zip_regular(specs[0], 1024 * 1024) or zip_hash(archive, specs[0]) != digest(nuspec):
            raise ValueError('Runtime-pack NuSpec differs from archive')
        # A truncated deps manifest must not silently leave a bundled runtime
        # component unchecked. This test package is untrimmed: require complete
        # pack asset coverage, apart from the pack's own two metadata files.
        for kind, prefix in (('runtime', 'runtimes/linux-x64/lib/net10.0/'),
                             ('native', 'runtimes/linux-x64/native/')):
            packed, all_names = set(), set()
            for entry in archive.infolist():
                if not entry.filename.startswith(prefix) or entry.is_dir():
                    continue
                name = entry.filename[len(prefix):]
                if not NAME.fullmatch(name) or name in ('.', '..') or name in all_names or not zip_regular(entry, MAX_RUNTIME_ASSET):
                    raise ValueError('Unexpected runtime-pack asset path')
                all_names.add(name)
                if kind == 'runtime' and name in ('Microsoft.NETCore.App.deps.json', 'Microsoft.NETCore.App.runtimeconfig.json'):
                    if os.path.lexists(bundle / name):
                        raise ValueError('Unexpected bundled runtime-pack metadata')
                    continue
                packed.add(name)
            if packed != set(assets[kind]):
                raise ValueError('Runtime-pack assets and bundle manifest differ')
        seen = set()
        total = 0
        for kind, entries_for_kind in assets.items():
            for asset in entries_for_kind:
                if not isinstance(asset, str) or not NAME.fullmatch(asset) or asset in ('.', '..') or asset in seen:
                    raise ValueError('Invalid or duplicate runtime asset')
                seen.add(asset)
                source = ('runtimes/linux-x64/lib/net10.0/' if kind == 'runtime' else 'runtimes/linux-x64/native/') + asset
                cache_file = regular_within(directory, source)
                bundled_file = regular_within(bundle, asset)
                total += cache_file.stat().st_size
                if total > 2 * 1024 * 1024 * 1024:
                    raise ValueError('Runtime assets exceed total size limit')
                source_digest = digest(cache_file)
                if source_digest != digest(bundled_file) or source_digest != zip_hash(archive, member(source, MAX_RUNTIME_ASSET)):
                    raise ValueError('Runtime asset differs from archive or bundle: ' + asset)
                checked.append({'asset': asset, 'kind': kind, 'sha256': source_digest.hex()})
        # Require core anchors in addition to every manifest-listed asset.
        if not {'System.Private.CoreLib.dll', 'libcoreclr.so', 'libhostpolicy.so'}.issubset(seen):
            raise ValueError('Runtime manifest lacks required core anchors')
        for name in NOTICE_NAMES:
            entry = member(name, 1024 * 1024)
            content = archive.read(entry)
            if hashlib.sha256(content).digest() != digest(regular_within(directory, name)):
                raise ValueError('Runtime notice differs from cache: ' + name)
            notice_bytes[name] = content

    destination.mkdir()
    for name, content in notice_bytes.items():
        with (destination / name).open('xb') as output:
            output.write(content)
    report = {'schema': 1, 'package': PACKAGE, 'version': version, 'target': TARGET,
              'archiveSha256': digest(archive_path).hex(), 'nuspecSha256': digest(nuspec).hex(),
              'runtimeconfigSha256': digest(Path(runtimeconfig)).hex(), 'depsSha256': digest(Path(deps)).hex(),
              'assets': checked, 'notices': [{'name': name, 'sha256': hashlib.sha256(content).hexdigest()}
                                            for name, content in notice_bytes.items()],
              'note': 'Local consistency only; not package-origin authentication, apphost coverage or complete licence review.'}
    with (destination / 'index.json').open('x', encoding='utf-8') as output:
        json.dump(report, output, indent=2)
        output.write('\n')
    return len(checked)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for option in ('runtimeconfig', 'deps', 'package-root', 'bundle', 'destination'):
        parser.add_argument('--' + option, required=True, type=Path)
    args = parser.parse_args()
    try:
        count = stage(args.runtimeconfig, args.deps, args.package_root, args.bundle, args.destination)
    except (OSError, ValueError, KeyError, TypeError, ET.ParseError, zipfile.BadZipFile) as error:
        parser.exit(1, f'Cannot stage .NET runtime notices: {error}\n')
    print(f'Staged two .NET runtime notices after {count} asset checks; other notices require review.')


if __name__ == '__main__':
    main()
