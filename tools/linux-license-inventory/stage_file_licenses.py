#!/usr/bin/env python3
"""Copy available NuGet licence files for byte-matched bundle assets, for local test packages.

Packages without a licence file and vendored assets remain a separate human review.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import re
import stat
import zipfile

from inventory import digest, inventory, regular_within, within


def regular_zip_entry(entry):
    """Reject explicit Unix symlinks and special files without extracting them."""
    if entry.is_dir() or entry.file_size > 1024 * 1024:
        return False
    kind = stat.S_IFMT(entry.external_attr >> 16) if entry.create_system == 3 else 0
    return kind in (0, stat.S_IFREG)


def stage(deps, package_root, bundle, destination):
    bundle, package_root = Path(bundle).resolve(strict=True), Path(package_root)
    destination = Path(os.path.abspath(destination))
    try:
        relative = destination.relative_to(bundle)
    except ValueError as error:
        raise ValueError('Licence destination must be inside the bundle') from error
    if not relative.parts:
        raise ValueError('Licence destination must be a new subdirectory')
    parent = bundle
    for component in relative.parts[:-1]:
        parent = parent / component
        if parent.is_symlink() or not parent.is_dir():
            raise ValueError('Licence destination parent is missing or linked')
    if destination.exists() or destination.is_symlink():
        raise ValueError('Licence destination already exists')
    report = inventory(deps, package_root, bundle)
    selected = []
    for item in report['packages']:
        meta = item.get('metadata', {})
        if item.get('error') or meta.get('error') or item.get('unresolvedAssets'):
            raise ValueError('Cannot review all NuGet inputs for ' + item['package'])
        if item.get('shippedAssets') and (not item.get('contentHashMatchesLocalMetadata') or not item.get('archiveHashMatchesLocalCache')):
            raise ValueError('NuGet cache does not match local package metadata: ' + item['package'])
        if not item.get('shippedAssets'):
            continue
        parts = item['package'].split('/')
        if len(parts) != 2 or any(part in ('.', '..') or not re.fullmatch(r'[A-Za-z0-9_.+-]+', part) for part in parts):
            raise ValueError('Invalid package identity')
        name, version = parts
        directory = within(package_root, name.lower() + '/' + version.lower())
        archive = regular_within(directory, name.lower() + '.' + version.lower() + '.nupkg')
        with zipfile.ZipFile(archive) as source:
            specs = [entry for entry in source.infolist() if entry.filename.lower() == name.lower() + '.nuspec']
            if len(specs) != 1 or not regular_zip_entry(specs[0]):
                raise ValueError('Missing, duplicate or invalid package metadata: ' + item['package'])
            if hashlib.sha256(source.read(specs[0])).hexdigest() != meta.get('nuspecSha256'):
                raise ValueError('Cached package metadata differs from the archive: ' + item['package'])
            if meta['licenseType'] == 'file':
                path = meta.get('license', '').replace('\\', '/')
                selection = 'nuspec-file'
            elif meta['licenseType'] == 'expression':
                # Some SPDX-expression packages also include a root licence file.
                # Keep it without claiming it covers embedded native components.
                candidates = [entry for entry in source.infolist()
                              if entry.filename.lower() in ('license', 'license.txt', 'license.md')]
                if not candidates:
                    continue
                if len(candidates) != 1:
                    raise ValueError('Ambiguous root licence files: ' + item['package'])
                path = candidates[0].filename
                selection = 'root-file-with-expression'
            else:
                continue
            within(directory, path)  # validate before looking up the zip member
            filename = PurePosixPath(path).name
            matching = [entry for entry in source.infolist() if entry.filename == path]
            if len(matching) != 1 or not regular_zip_entry(matching[0]):
                raise ValueError('Missing, duplicate or invalid declared licence: ' + item['package'])
            content = source.read(matching[0])
        local = regular_within(directory, path)
        if not content or hashlib.sha256(content).digest() != digest(local):
            raise ValueError('Declared licence differs from cached package: ' + item['package'])
        selected.append((name, version, filename, content, path, selection, meta.get('license', '')))
    if not selected:
        raise ValueError('No declared licence files matched bundled packages')
    destination.mkdir()
    entries = []
    for name, version, filename, content, source, selection, declaration in selected:
        folder = destination / name / version
        folder.mkdir(parents=True, exist_ok=False)
        with (folder / filename).open('xb') as out:
            out.write(content)
        entries.append({'package': name, 'version': version, 'originalPath': source, 'selection': selection,
                        'nuspecLicense': declaration,
                        'sha256': hashlib.sha256(content).hexdigest()})
    with (destination / 'index.json').open('x', encoding='utf-8') as out:
        json.dump({'schema': 1, 'files': entries,
                   'note': 'Only available package licence files are included; other notices require separate review.'}, out, indent=2)
        out.write('\n')
    return len(entries)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--deps', required=True, type=Path)
    parser.add_argument('--package-root', required=True, type=Path)
    parser.add_argument('--bundle', required=True, type=Path)
    parser.add_argument('--destination', required=True, type=Path)
    args = parser.parse_args()
    try:
        count = stage(args.deps, args.package_root, args.bundle, args.destination)
    except (OSError, ValueError, KeyError, zipfile.BadZipFile) as error:
        parser.exit(1, f'Cannot stage NuGet licence files: {error}\n')
    print(f'Staged {count} NuGet licence files; other notices require separate review.')


if __name__ == '__main__':
    main()
