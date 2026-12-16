#!/usr/bin/env python3
"""Stage pinned upstream texts for the exact locally built test-package inputs.

This is supplemental provenance evidence, not a licence determination or proof
that the referenced source commit produced a binary. It never uses the network.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import re
from urllib.parse import urlsplit
import zipfile

from inventory import digest, inventory, regular_within, within
from stage_file_licenses import regular_zip_entry
from stage_expression_templates import asset_digest

MANIFEST = Path(__file__).with_name('upstream-evidence.json')
FIELDS = {'package', 'archiveSha256', 'nuspecSha256', 'asset', 'assetSha256',
          'text', 'textSha256', 'sourceRevision', 'sourceUrl', 'basis'}
HEX = re.compile(r'\A[0-9a-f]{64}\Z')
REVISION = re.compile(r'\A[0-9a-f]{40}\Z')
IDENTITY = re.compile(r'\A[A-Za-z0-9_+.-]+\Z')


def _object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError('Duplicate evidence manifest property')
        result[key] = value
    return result


def _records(manifest):
    manifest = Path(manifest)
    if manifest.is_symlink() or not manifest.is_file() or manifest.stat().st_size > 65536:
        raise ValueError('Invalid evidence manifest')
    data = json.loads(manifest.read_text(encoding='utf-8'), object_pairs_hook=_object)
    if set(data) != {'schema', 'entries'} or type(data['schema']) is not int or data['schema'] != 1:
        raise ValueError('Invalid evidence manifest schema')
    entries = data['entries']
    if not isinstance(entries, list) or not 0 < len(entries) <= 64:
        raise ValueError('Invalid evidence manifest entries')
    seen = set()
    for entry in entries:
        if not isinstance(entry, dict) or set(entry) != FIELDS or any(not isinstance(v, str) for v in entry.values()):
            raise ValueError('Invalid evidence record')
        parts = entry['package'].split('/')
        if len(parts) != 2 or any(p in ('.', '..') or not IDENTITY.fullmatch(p) for p in parts):
            raise ValueError('Invalid evidence package identity')
        if entry['package'].lower() in seen:
            raise ValueError('Duplicate evidence package')
        seen.add(entry['package'].lower())
        if any(not HEX.fullmatch(entry[field]) for field in ('archiveSha256', 'nuspecSha256', 'assetSha256', 'textSha256')):
            raise ValueError('Invalid evidence checksum')
        if not REVISION.fullmatch(entry['sourceRevision']) or len(entry['basis']) not in range(1, 513):
            raise ValueError('Invalid evidence source')
        url = urlsplit(entry['sourceUrl'])
        allowed_suffixes = tuple('/' + entry['sourceRevision'] + '/' + name
                                 for name in ('LICENSE', 'LICENSE.txt', 'license.txt', 'License.html'))
        if (url.scheme != 'https' or url.netloc != 'raw.githubusercontent.com' or url.query or url.fragment or
            not url.path.endswith(allowed_suffixes)):
            raise ValueError('Invalid upstream source URL')
        text = PurePosixPath(entry['text'])
        if len(text.parts) != 2 or text.parts[0] != 'upstream' or not re.fullmatch(r'[A-Za-z0-9_.+-]+\.txt', text.parts[1]):
            raise ValueError('Invalid upstream evidence text path')
        yield entry


def stage(deps, package_root, bundle, destination, *, manifest=MANIFEST):
    bundle, package_root = Path(bundle).resolve(strict=True), Path(package_root)
    destination = Path(os.path.abspath(destination))
    try:
        relative = destination.relative_to(bundle)
    except ValueError as error:
        raise ValueError('Evidence destination must be inside the bundle') from error
    if not relative.parts:
        raise ValueError('Evidence destination must be a new subdirectory')
    parent = bundle
    for part in relative.parts[:-1]:
        parent = parent / part
        if parent.is_symlink() or not parent.is_dir():
            raise ValueError('Evidence destination parent is missing or linked')
    if destination.exists() or destination.is_symlink():
        raise ValueError('Evidence destination already exists')

    records = list(_records(manifest))
    report = inventory(deps, package_root, bundle)
    items = {}
    for item in report['packages']:
        key = item['package'].lower()
        if key in items:
            raise ValueError('Ambiguous NuGet package identity')
        items[key] = item
    selected = []
    for record in records:
        name, version = record['package'].split('/')
        item = items.get(record['package'].lower())
        if item is None or item.get('error') or item.get('unresolvedAssets'):
            raise ValueError('Expected NuGet package is missing or unresolved: ' + record['package'])
        meta = item.get('metadata', {})
        if (meta.get('error') or meta.get('id', '').lower() != name.lower() or meta.get('version') != version or
            meta.get('licenseType') or meta.get('license') or meta.get('nuspecSha256') != record['nuspecSha256'] or
            not item.get('contentHashMatchesLocalMetadata') or not item.get('archiveHashMatchesLocalCache')):
            raise ValueError('NuGet identity or metadata differs from the evidence: ' + record['package'])
        assets = item.get('shippedAssets', [])
        if (len(assets) != 1 or assets[0]['asset'] != record['asset'] or assets[0]['sha256'] != record['assetSha256'] or
            not assets[0]['bundlePaths']):
            raise ValueError('Bundled asset differs from the evidence: ' + record['package'])
        for path in assets[0]['bundlePaths']:
            if digest(regular_within(bundle, path)).hex() != record['assetSha256']:
                raise ValueError('Bundled asset changed: ' + record['package'])
        directory = within(package_root, name.lower() + '/' + version.lower())
        archive = regular_within(directory, name.lower() + '.' + version.lower() + '.nupkg')
        if digest(archive).hex() != record['archiveSha256']:
            raise ValueError('NuGet archive differs from the evidence: ' + record['package'])
        with zipfile.ZipFile(archive) as source:
            specs = [e for e in source.infolist() if e.filename.lower() == name.lower() + '.nuspec']
            members = [e for e in source.infolist() if e.filename == record['asset']]
            if (len(specs) != 1 or not regular_zip_entry(specs[0]) or
                hashlib.sha256(source.read(specs[0])).hexdigest() != record['nuspecSha256'] or
                len(members) != 1 or asset_digest(source, members[0]) != record['assetSha256']):
                raise ValueError('NuGet archive metadata or binary differs from the evidence: ' + record['package'])
        text = regular_within(Path(manifest).parent, record['text'])
        if text.stat().st_size not in range(1, 1048577):
            raise ValueError('Invalid upstream text size')
        content = text.read_bytes()
        if hashlib.sha256(content).hexdigest() != record['textSha256']:
            raise ValueError('Upstream text differs from the evidence: ' + record['package'])
        selected.append((record, content))

    destination.mkdir()
    index = []
    for record, content in selected:
        name, version = record['package'].split('/')
        folder = destination / name / version
        folder.mkdir(parents=True, exist_ok=False)
        with (folder / 'UPSTREAM-LICENSE.txt').open('xb') as output:
            output.write(content)
        index.append({**record, 'selection': 'upstream-version-evidence',
                      'stagedPath': name + '/' + version + '/UPSTREAM-LICENSE.txt'})
    with (destination / 'index.json').open('x', encoding='utf-8') as output:
        json.dump({'schema': 1, 'files': index,
                   'note': 'Supplemental upstream texts only. Package-to-source links are not independently verified; other licences and notices require review.'}, output, indent=2)
        output.write('\n')
    return len(index)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--deps', required=True, type=Path)
    parser.add_argument('--package-root', required=True, type=Path)
    parser.add_argument('--bundle', required=True, type=Path)
    parser.add_argument('--destination', required=True, type=Path)
    args = parser.parse_args()
    try:
        count = stage(args.deps, args.package_root, args.bundle, args.destination)
    except (OSError, ValueError, KeyError, TypeError, zipfile.BadZipFile) as error:
        parser.exit(1, f'Cannot stage upstream evidence: {error}\n')
    print(f'Staged {count} supplemental upstream texts; package licence review is incomplete.')


if __name__ == '__main__':
    main()
