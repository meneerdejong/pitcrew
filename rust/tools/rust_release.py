"""Prepare portable PitCrew RUST bundles and assemble an externally signed release envelope."""
import argparse
import base64
import filecmp
import hashlib
import json
import os
from pathlib import Path
import re
import runpy
import shutil
import tempfile
import time
import zipfile


def platform_files(target):
    vr = "vr/OpenVR-LICENSE.txt"
    if target == "windows-x64":
        return ["pitcrew-rust.exe", "onnxruntime.dll", "sherpa-onnx-c-api.dll",
                "vr/pitcrew-vr-host.exe", "vr/openvr_api.dll", vr, "LICENSE.txt", "THIRD-PARTY-NOTICES.md"], [
                    "onnxruntime_providers_shared.dll", "sherpa-onnx-cxx-api.dll"]
    return ["pitcrew-rust", "libonnxruntime.so", "libsherpa-onnx-c-api.so",
            "bridge/pitcrew-proton-bridge", "bridge/pitcrew-proton-bridge.exe",
            "vr/pitcrew-vr-host", "vr/libopenvr_api.so", vr, "LICENSE.txt", "THIRD-PARTY-NOTICES.md"], [
                "libsherpa-onnx-cxx-api.so", "libonnxruntime_providers_shared.so"]


def verify_bridge(build):
    source = Path(__file__).resolve().parents[2] / "tools/proton-shm-bridge"
    runpy.run_path(str(source / "verify_inputs.py"))["verify"](source)
    for name in ("pitcrew-proton-bridge", "bin/pitcrew-proton-bridge.exe"):
        staged = build / "bridge" / Path(name).name
        if not filecmp.cmp(source / name, staged, shallow=False):
            raise ValueError(f"Staged Proton bridge differs from the verified source: {staged}")


def publish_new(temporary, final):
    # Both files are on this filesystem. Never overwrite an earlier product or a concurrent preparation.
    os.link(temporary, final)


def contains(path, token):
    previous = b""
    with path.open("rb") as stream:
        while block := stream.read(1024 * 1024):
            span = previous + block
            if token in span:
                return True
            previous = span[-len(token):]
    return False


def prepare(args):
    build = args.build_dir.resolve(strict=True)
    required, optional = platform_files(args.target)
    if not re.fullmatch(r"(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)", args.version):
        raise ValueError("Expected a release version with three numeric components")
    if args.sequence < 1 or args.expires <= time.time():
        raise ValueError("The sequence must be positive and the expiry in the future")
    marker = f"PITCREW-RUST-NATIVE/1/{args.target}/{args.version}/END".encode()
    if not contains(build / required[0], marker):
        raise ValueError("This executable does not identify itself as the requested PitCrew RUST build")
    names = [(build / name, name) for name in required + [n for n in optional if (build / n).is_file()]]
    if args.voices:
        voices = args.voices.resolve(strict=True)
        for directory, children, files in os.walk(voices, followlinks=False):
            children[:] = sorted(n for n in children if not (Path(directory) / n).is_symlink())
            for name in sorted(files):
                file = Path(directory) / name
                if file.is_file() and not file.is_symlink() and file.resolve().is_relative_to(voices):
                    names.append((file, "Voices/" + file.relative_to(voices).as_posix()))
    for file, _ in names:
        if not file.is_file():
            raise ValueError(f"Missing package component {file}")
    if args.target == "linux-x64":
        verify_bridge(build)
    directory = args.output.resolve() / "pitcrew-rust-v1" / args.target
    directory.mkdir(parents=True, exist_ok=True)
    basename = f"PitCrew-Rust-{args.version}-{args.target}.zip"
    metadata = directory / (basename + ".metadata.json")
    with tempfile.TemporaryDirectory(dir=directory) as work:
        bundle = Path(work) / basename
        with zipfile.ZipFile(bundle, "x", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as archive:
            for file, name in names:
                if args.target == "linux-x64" and name in {
                    "pitcrew-rust", "vr/pitcrew-vr-host", "bridge/pitcrew-proton-bridge"
                }:
                    info = zipfile.ZipInfo.from_file(file, name)
                    info.create_system = 3
                    info.external_attr = 0o100755 << 16
                    info.compress_type = zipfile.ZIP_DEFLATED
                    with file.open("rb") as source, archive.open(info, "w") as entry:
                        shutil.copyfileobj(source, entry, 1024 * 1024)
                else:
                    archive.write(file, name)
        size = bundle.stat().st_size
        if not 0 < size <= 1536 * 1024 * 1024:
            raise ValueError("Bundle exceeds the Rust update channel package limit")
        with bundle.open("rb") as stream:
            sha = hashlib.sha256()
            while block := stream.read(1024 * 1024):
                sha.update(block)
            digest = sha.hexdigest()
        body = {"schema": "pitcrew-rust-release-v1", "product": "pitcrew-rust",
                "target": args.target, "version": args.version, "sequence": args.sequence,
                "expires": args.expires, "file": basename, "size": size, "sha256": digest}
        descriptor = Path(work) / "metadata.json"
        descriptor.write_bytes(json.dumps(body, separators=(",", ":"), ensure_ascii=True).encode())
        publish_new(bundle, directory / basename)
        try:
            publish_new(descriptor, metadata)
        except OSError:
            (directory / basename).unlink()
            raise
    print(metadata)


def fixed_signature(signature):
    # OpenSSL ECDSA signatures on P-256 use a short DER sequence containing two signed integers.
    if len(signature) < 8 or signature[0] != 0x30 or signature[1] != len(signature) - 2:
        raise ValueError("Expected a DER-encoded ECDSA P-256 signature")
    offset = 2
    numbers = []
    for _ in range(2):
        if signature[offset:offset+1] != b"\x02" or offset + 2 > len(signature):
            raise ValueError("Invalid ECDSA signature integer")
        size = signature[offset+1]
        value = signature[offset+2:offset+2+size]
        if not 0 < size <= 33 or len(value) != size or value[0] & 128:
            raise ValueError("Invalid ECDSA signature integer")
        number = int.from_bytes(value, "big")
        if not 0 < number < 1 << 256:
            raise ValueError("P-256 integer outside range")
        numbers.append(number.to_bytes(32))
        offset += size + 2
    if offset != len(signature):
        raise ValueError("Trailing bytes after ECDSA signature")
    return b"".join(numbers)


def envelope(args):
    payload = args.metadata.read_bytes()
    if len(payload) > 4096 or json.loads(payload).get("schema") != "pitcrew-rust-release-v1":
        raise ValueError("Expected prepared PitCrew RUST release metadata")
    raw = fixed_signature(args.signature.read_bytes())
    doc = {"payload": base64.b64encode(payload).decode("ascii"),
           "signature": base64.b64encode(raw).decode("ascii")}
    path = args.output or args.metadata.parent / "release.json"
    with path.open("x", encoding="utf-8") as file:
        json.dump(doc, file, separators=(",", ":"))
    print(path)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    cmds = parser.add_subparsers(dest="action", required=True)
    build = cmds.add_parser("prepare")
    build.add_argument("--target", required=True, choices=["windows-x64", "linux-x64"])
    build.add_argument("--version", required=True)
    build.add_argument("--build-dir", required=True, type=Path)
    build.add_argument("--output", required=True, type=Path)
    build.add_argument("--sequence", required=True, type=int)
    build.add_argument("--expires", required=True, type=int, help="Unix timestamp in UTC")
    build.add_argument("--voices", type=Path, help="Include an optional distributable Voices directory")
    sign = cmds.add_parser("envelope")
    sign.add_argument("--metadata", required=True, type=Path)
    sign.add_argument("--signature", required=True, type=Path, help="Detached ECDSA P-256/SHA-256 signature in DER")
    sign.add_argument("--output", type=Path)
    arguments = parser.parse_args()
    try:
        (prepare if arguments.action == "prepare" else envelope)(arguments)
    except (OSError, ValueError) as error:
        parser.exit(1, str(error) + "\n")
