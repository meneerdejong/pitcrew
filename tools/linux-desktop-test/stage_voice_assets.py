#!/usr/bin/env python3
"""Validate and stage the pinned speech fixtures for a local Linux test package.

Never copy the user's Piper voices or the separately downloaded Speech models.
"""
import argparse
import hashlib
import re
import shutil
import stat
from pathlib import Path, PurePosixPath

SUPERTONIC = (
    'duration_predictor.int8.onnx', 'text_encoder.int8.onnx', 'vector_estimator.int8.onnx',
    'vocoder.int8.onnx', 'tts.json', 'unicode_indexer.bin', 'voice.bin',
    'LICENSE-CODE.txt', 'LICENSE-MODEL.txt',
)
WAKE_WORD = (
    'encoder-epoch-12-avg-2-chunk-16-left-64.int8.onnx',
    'decoder-epoch-12-avg-2-chunk-16-left-64.int8.onnx',
    'joiner-epoch-12-avg-2-chunk-16-left-64.int8.onnx',
    'tokens.txt', 'keywords.txt', 'silero_vad.onnx',
)
ESPEAK_REQUIRED = ('phontab', 'phondata', 'phonindex', 'intonations', 'en_dict', 'COPYING')
MANIFEST = Path(__file__).with_name('public_voice_assets.sha256')


def regular(path: Path) -> None:
    try:
        metadata = path.lstat()
    except FileNotFoundError as error:
        raise ValueError(f'Missing required voice fixture asset: {path}') from error
    if not stat.S_ISREG(metadata.st_mode) or metadata.st_size <= 0:
        raise ValueError(f'Voice asset is not a nonempty regular file: {path}')


def directory(path: Path) -> None:
    try:
        mode = path.lstat().st_mode
    except FileNotFoundError as error:
        raise ValueError(f'Missing voice fixture directory: {path}') from error
    if not stat.S_ISDIR(mode):
        raise ValueError(f'Voice directory is not a real directory: {path}')


def digest(path: Path) -> str:
    value = hashlib.sha256()
    with path.open('rb') as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b''):
            value.update(block)
    return value.hexdigest()


def read_manifest(path: Path) -> list[tuple[PurePosixPath, str]]:
    records: dict[PurePosixPath, str] = {}
    for line in path.read_text(encoding='utf-8').splitlines():
        match = re.fullmatch(r'([0-9a-f]{64})  ([^\\\x00-\x1f]+)', line)
        if not match:
            raise ValueError('Invalid voice fixture hash manifest')
        raw = match[2]
        name = PurePosixPath(raw)
        if name.is_absolute() or any(part in ('', '.', '..') for part in raw.split('/')) or name.parts[0] not in ('supertonic-3', 'espeak-ng-data', 'wake-word'):
            raise ValueError('Unsafe voice fixture path in manifest')
        if name in records:
            raise ValueError('Duplicate voice fixture asset in manifest')
        records[name] = match[1]
    required = {PurePosixPath('supertonic-3') / name for name in SUPERTONIC}
    required |= {PurePosixPath('wake-word') / name for name in WAKE_WORD}
    required |= {PurePosixPath('espeak-ng-data') / name for name in ESPEAK_REQUIRED}
    if not required.issubset(records):
        raise ValueError('Voice fixture hash manifest is incomplete')
    return sorted(records.items())


def stage(source: Path, destination: Path | None = None, manifest: Path = MANIFEST) -> int:
    directory(source)
    supertonic, espeak, wake = (source / name for name in ('supertonic-3', 'espeak-ng-data', 'wake-word'))
    for folder in (supertonic, espeak, wake):
        directory(folder)
    records = read_manifest(manifest)
    if destination is not None:
        if destination.exists() or destination.is_symlink():
            raise ValueError(f'Voice destination already exists: {destination}')
    for relative, expected in records:
        path = source.joinpath(*relative.parts)
        parent = source
        for part in relative.parts[:-1]:
            parent = parent / part
            directory(parent)
        regular(path)
        if digest(path) != expected:
            raise ValueError(f'Voice fixture asset checksum mismatch: {relative}')
        if destination is not None:
            target = destination.joinpath(*relative.parts)
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(path, target, follow_symlinks=False)
            regular(target)
            if digest(target) != expected:
                raise ValueError(f'Staged voice asset checksum mismatch: {relative}')
    if destination is not None:
        shutil.copyfile(manifest, destination / 'SHA256SUMS.txt', follow_symlinks=False)
    return len(records)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('source', type=Path)
    parser.add_argument('destination', type=Path, nargs='?')
    args = parser.parse_args()
    try:
        count = stage(args.source, args.destination)
    except (OSError, ValueError) as error:
        parser.exit(1, f'Cannot package voices: {error}\n')
    print(f'{"Staged" if args.destination else "Validated"} {count} voice fixture assets.')


if __name__ == '__main__':
    main()
