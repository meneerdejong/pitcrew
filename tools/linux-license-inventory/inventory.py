#!/usr/bin/env python3
"""Inventory packaged NuGet runtime assets and their locally declared licence metadata.

This is evidence for a human review, not an SBOM, legal clearance, or a publisher.
It reads only and never downloads packages or changes a bundle.
"""
import argparse
import base64
import hashlib
import json
from pathlib import Path, PurePosixPath
import tarfile
from urllib.parse import urlsplit, urlunsplit
import xml.etree.ElementTree as ET


def digest(path, algorithm='sha256'):
    value = hashlib.new(algorithm)
    with path.open('rb') as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b''):
            value.update(block)
    return value.digest()


def within(root, relative):
    """Do not follow package metadata outside its cache directory."""
    name = PurePosixPath(relative.replace('\\', '/'))
    if name.is_absolute() or not name.parts or any(part in ('', '.', '..') for part in relative.replace('\\', '/').split('/')):
        raise ValueError('Invalid package-relative path')
    result = root.joinpath(*name.parts).resolve()
    if not result.is_relative_to(root.resolve()):
        raise ValueError('Package-relative path escapes its directory')
    return result


def regular_within(root, relative):
    """Cache metadata and archives must be regular files, not symbolic links."""
    result = within(root, relative)
    current = Path(root)
    for part in PurePosixPath(relative.replace('\\', '/')).parts:
        current = current / part
        if current.is_symlink():
            raise ValueError('Linked NuGet metadata or archive')
    if not result.is_file():
        raise ValueError('Missing NuGet metadata or archive')
    return result


def public_url(value, *, origin_only=False):
    """Exclude credentials, queries and fragments from persisted evidence."""
    if not isinstance(value, str):
        return ''
    try:
        parsed = urlsplit(value)
        if parsed.scheme.lower() not in ('http', 'https') or not parsed.hostname:
            return ''
        host = parsed.hostname
        if ':' in host:
            host = '[' + host + ']'
        port = ':' + str(parsed.port) if parsed.port is not None else ''
        return urlunsplit((parsed.scheme.lower(), host + port, '' if origin_only else parsed.path, '', ''))
    except ValueError:
        return ''


def metadata(package_dir):
    files = list(package_dir.glob('*.nuspec'))
    if len(files) != 1:
        return {'error': 'missing or ambiguous nuspec'}
    try:
        nuspec = regular_within(package_dir, files[0].name)
    except (OSError, ValueError) as error:
        return {'error': str(error)}
    root = ET.parse(nuspec).getroot()
    namespace = root.tag.partition('}')[0] + '}' if root.tag.startswith('{') else ''
    item = root.find(namespace + 'metadata')
    if item is None:
        return {'error': 'missing nuspec metadata'}
    def field(name):
        node = item.find(namespace + name)
        return (node.text or '').strip() if node is not None else ''
    licence = item.find(namespace + 'license')
    repository = item.find(namespace + 'repository')
    result = {'id': field('id'), 'version': field('version'), 'authors': field('authors'),
              'copyright': field('copyright'), 'license': (licence.text or '').strip() if licence is not None else '',
              'licenseType': licence.get('type', '') if licence is not None else '', 'licenseUrl': public_url(field('licenseUrl')),
              'projectUrl': public_url(field('projectUrl')), 'repositoryUrl': public_url(repository.get('url', '')) if repository is not None else '',
              'nuspecSha256': digest(nuspec).hex()}
    if result['licenseType'] == 'file':
        try:
            licence_file = within(package_dir, result['license'])
            if not licence_file.is_file():
                raise ValueError('missing licence file')
            result['licenseFileSha256'] = digest(licence_file).hex()
        except (OSError, ValueError) as error:
            result['licenseFileError'] = str(error)
    return result


def inventory(deps_file, package_root, bundle):
    deps_file, package_root, bundle = map(Path, (deps_file, package_root, bundle))
    document = json.loads(deps_file.read_text(encoding='utf-8'))
    target = document['runtimeTarget']['name']
    targets, libraries = document['targets'][target], document['libraries']
    # Publishing flattens most files; only matching an actual byte-for-byte copy
    # proves a dependency asset is present. Missing assets still need review.
    by_name = {}
    for path in bundle.rglob('*'):
        if path.is_file() and not path.is_symlink():
            by_name.setdefault(path.name, []).append(path)
    packages = []
    for name, package in sorted(libraries.items()):
        if package.get('type') != 'package':
            continue
        try:
            directory = within(package_root, package['path'])
            declared = metadata(directory)
        except (KeyError, OSError, ValueError, ET.ParseError) as error:
            packages.append({'package': name, 'error': str(error)})
            continue
        archive = directory / (directory.parent.name + '.' + directory.name + '.nupkg')
        try:
            # NuGet's contentHash excludes package-signature metadata; it is not
            # the raw signed .nupkg hash. Compare like with like, without claiming
            # that either local metadata file authenticates the other.
            cache_info = json.loads(regular_within(directory, '.nupkg.metadata').read_text(encoding='utf-8'))
            if not isinstance(cache_info, dict):
                raise ValueError('Invalid NuGet cache metadata')
            cached = cache_info['contentHash']
            metadata_match = package.get('sha512', '') == 'sha512-' + cached
        except (OSError, ValueError, KeyError):
            metadata_match = None
            cache_info = {}
        try:
            cached_archive_hash = regular_within(directory, archive.name + '.sha512').read_text(encoding='ascii').strip()
            archive_match = cached_archive_hash == base64.b64encode(digest(regular_within(directory, archive.name), 'sha512')).decode('ascii')
        except (OSError, ValueError):
            archive_match = None
        shipped = []
        unresolved = []
        assets = targets.get(name, {})
        for kind in ('runtime', 'native', 'resources', 'runtimeTargets'):
            for asset, info in assets.get(kind, {}).items():
                if asset.endswith('/_._') or (kind == 'runtimeTargets' and info.get('rid') not in (None, 'linux-x64')):
                    continue
                try:
                    source = within(directory, asset)
                    source_hash = digest(source)
                    matches = [str(path.relative_to(bundle)) for path in by_name.get(source.name, []) if digest(path) == source_hash]
                    if matches:
                        shipped.append({'asset': asset, 'bundlePaths': sorted(matches), 'sha256': source_hash.hex()})
                    else:
                        unresolved.append({'asset': asset, 'reason': 'no byte-identical bundle file'})
                except (OSError, ValueError) as error:
                    unresolved.append({'asset': asset, 'reason': str(error)})
        packages.append({'package': name, 'contentHashMatchesLocalMetadata': metadata_match,
                         'archiveHashMatchesLocalCache': archive_match,
                         'cachedSourceOrigin': public_url(cache_info.get('source', ''), origin_only=True), 'metadata': declared,
                         'shippedAssets': shipped, 'unresolvedAssets': unresolved})
    return {'schema': 1, 'target': target, 'depsSha256': digest(deps_file).hex(), 'packages': packages,
            'limitations': ['NuGet metadata is publisher-supplied and is not independent licence verification.',
                            'Local cache hash comparisons are consistency checks, not signature or origin verification.',
                            'Runtime packs, native vendored code, web assets, fonts and voice models require separate review.',
                            'A matching package asset does not prove all embedded third-party notices are present.']}


def verify_archive(archive, report, deps_name):
    """Read the compressed archive without extracting it or trusting its names."""
    expected = {'PitCrew/' + path: asset['sha256']
                for package in report['packages'] for asset in package.get('shippedAssets', [])
                for path in asset['bundlePaths']}
    expected['PitCrew/' + deps_name] = report['depsSha256']
    seen, mismatched, duplicates = set(), [], []
    with tarfile.open(archive, 'r|gz') as stream:
        for member in stream:
            name = member.name.removeprefix('./')
            if name not in expected:
                continue
            if name in seen:
                duplicates.append(name)
                continue
            seen.add(name)
            if not member.isfile():
                mismatched.append(name)
                continue
            value = hashlib.sha256()
            with stream.extractfile(member) as data:
                for block in iter(lambda: data.read(1024 * 1024), b''):
                    value.update(block)
            if value.hexdigest() != expected[name]:
                mismatched.append(name)
    return {'archiveSha256': digest(Path(archive)).hex(), 'expected': len(expected),
            'matched': len(seen) - len(mismatched), 'missing': sorted(set(expected) - seen),
            'mismatched': sorted(mismatched), 'duplicates': sorted(duplicates)}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--deps', required=True, type=Path)
    parser.add_argument('--package-root', required=True, type=Path)
    parser.add_argument('--bundle', required=True, type=Path)
    parser.add_argument('--archive', type=Path, help='Also compare the recorded files with this local tar.gz without extracting it')
    parser.add_argument('--output', required=True, type=Path)
    args = parser.parse_args()
    try:
        result = inventory(args.deps, args.package_root, args.bundle)
        if args.archive is not None:
            result['archiveVerification'] = verify_archive(args.archive, result, args.deps.name)
        with args.output.open('x', encoding='utf-8') as out:
            json.dump(result, out, indent=2, ensure_ascii=False)
            out.write('\n')
    except (OSError, ValueError, KeyError, ET.ParseError, json.JSONDecodeError, tarfile.TarError) as error:
        parser.exit(1, f'Cannot inventory package licences: {error}\n')
    print(f"Inventoried {len(result['packages'])} NuGet packages; this is not licence clearance.")


if __name__ == '__main__':
    main()
