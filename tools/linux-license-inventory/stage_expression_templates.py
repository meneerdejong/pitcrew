#!/usr/bin/env python3
"""Stage generic SPDX templates and parsed NuSpec metadata for local test bundles.

Templates are not the packages' original licence files or a substitute for
copyright notices, NOTICE files, or a review of embedded native components.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import zipfile

from inventory import digest, inventory, regular_within, within
from stage_file_licenses import regular_zip_entry

REVISION = '8a04f0303d95c4f932210b118588c662665bd383'
TEMPLATES = {
    'MIT': '6d7c9e9d7d12c8d3753bdb24417b84819ba4d6c2f025c37948113d86dc81eef9',
    'Apache-2.0': '074e6e32c86a4c0ef8b3ed25b721ca23aca83df277cd88106ef7177c354615ff',
    'BSD-3-Clause': '5a93d5831e1297ab10fe643e1a631e83be392896da14ee2951285a79012df69d',
}
IDENTITY = re.compile(r'\A[A-Za-z0-9_.+-]+\Z')


def asset_digest(archive, entry):
    kind = stat.S_IFMT(entry.external_attr >> 16) if entry.create_system == 3 else 0
    if entry.is_dir() or kind not in (0, stat.S_IFREG) or not 0 < entry.file_size <= 256 * 1024 * 1024:
        raise ValueError('Invalid archived asset')
    result = hashlib.sha256()
    with archive.open(entry) as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b''):
            result.update(chunk)
    return result.hexdigest()


def stage(deps, package_root, bundle, destination, *, template_root=None):
    bundle, package_root = Path(bundle).resolve(strict=True), Path(package_root)
    destination = Path(os.path.abspath(destination))
    try:
        relative = destination.relative_to(bundle)
    except ValueError as error:
        raise ValueError('Template destination must be inside the bundle') from error
    if not relative.parts:
        raise ValueError('Template destination must be a new subdirectory')
    parent = bundle
    for part in relative.parts[:-1]:
        parent = parent / part
        if parent.is_symlink() or not parent.is_dir():
            raise ValueError('Template destination parent is missing or linked')
    if destination.exists() or destination.is_symlink():
        raise ValueError('Template destination already exists')

    root = Path(template_root) if template_root is not None else Path(__file__).with_name('spdx-templates')
    report = inventory(deps, package_root, bundle)
    selected = []
    used = set()
    for item in report['packages']:
        meta = item.get('metadata', {})
        if item.get('error') or meta.get('error') or item.get('unresolvedAssets'):
            raise ValueError('Cannot review all NuGet inputs: ' + item['package'])
        if not item.get('shippedAssets'):
            continue
        if not item.get('contentHashMatchesLocalMetadata') or not item.get('archiveHashMatchesLocalCache'):
            raise ValueError('NuGet cache metadata mismatch: ' + item['package'])
        if meta.get('licenseType') != 'expression':
            continue
        expression = meta.get('license')
        if expression not in TEMPLATES:
            raise ValueError('Unsupported expression requires review: ' + item['package'])
        parts = item['package'].split('/')
        if len(parts) != 2 or any(p in ('.', '..') or not IDENTITY.fullmatch(p) for p in parts):
            raise ValueError('Invalid package identity')
        name, version = parts
        if meta.get('id', '').lower() != name.lower() or meta.get('version') != version:
            raise ValueError('NuGet identity differs: ' + item['package'])
        directory = within(package_root, name.lower() + '/' + version.lower())
        archive = regular_within(directory, name.lower() + '.' + version.lower() + '.nupkg')
        with zipfile.ZipFile(archive) as source:
            specs = [x for x in source.infolist() if x.filename.lower() == name.lower() + '.nuspec']
            if len(specs) != 1 or not regular_zip_entry(specs[0]) or hashlib.sha256(source.read(specs[0])).hexdigest() != meta.get('nuspecSha256'):
                raise ValueError('Archived NuSpec differs: ' + item['package'])
            assets = []
            for asset in item['shippedAssets']:
                if not asset['bundlePaths']:
                    raise ValueError('Missing bundled asset: ' + item['package'])
                entries = [x for x in source.infolist() if x.filename == asset['asset']]
                if len(entries) != 1 or asset_digest(source, entries[0]) != asset['sha256']:
                    raise ValueError('Archived asset differs: ' + item['package'])
                for path in asset['bundlePaths']:
                    if digest(regular_within(bundle, path)).hex() != asset['sha256']:
                        raise ValueError('Bundled asset differs: ' + item['package'])
                assets.append({'asset': asset['asset'], 'sha256': asset['sha256'], 'bundlePaths': asset['bundlePaths']})
        selected.append({'package': item['package'], 'nuspecLicenseExpression': expression,
                         'nuspecCopyright': meta.get('copyright', ''), 'nuspecSha256': meta['nuspecSha256'],
                         'archiveSha256': digest(archive).hex(), 'assets': assets})
        used.add(expression)
    if not selected:
        raise ValueError('No supported expression packages matched bundled assets')
    templates = {}
    for expression in sorted(used):
        file = regular_within(root, expression + '.txt')
        content = file.read_bytes()
        if not content or hashlib.sha256(content).hexdigest() != TEMPLATES[expression]:
            raise ValueError('SPDX template differs: ' + expression)
        templates[expression] = content
    destination.mkdir()
    for expression, content in templates.items():
        with (destination / (expression + '.txt')).open('xb') as output:
            output.write(content)
    index = {'schema': 1, 'selection': 'generic-spdx-template-and-parsed-nuspec-metadata',
             'note': 'Generic SPDX text is not the original package licence or proof of notice/copyright coverage. Empty copyright is missing metadata, not resolved. Embedded native code and NOTICE files need separate review.',
             'templates': [{'expression': e, 'sha256': TEMPLATES[e], 'stagedPath': e + '.txt',
                            'sourceUrl': 'https://raw.githubusercontent.com/spdx/license-list-data/' + REVISION + '/text/' + e + '.txt'} for e in sorted(used)],
             'packages': selected}
    with (destination / 'index.json').open('x', encoding='utf-8') as output:
        json.dump(index, output, indent=2, ensure_ascii=True)
        output.write('\n')
    return len(selected)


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
        parser.exit(1, f'Cannot stage generic licence templates: {error}\n')
    print(f'Staged generic SPDX templates for {count} NuGet packages; notice and copyright review remains open.')


if __name__ == '__main__':
    main()
