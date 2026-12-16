"""Fixed remote Linux publisher operations, sent through SSH, never installed.

No signing key material is sent here. The MySQL credential stays on Matrix.
File publication uses hard links without replacing destinations.
"""
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import stat
import subprocess
import sys


def fail(message):
    raise ValueError(message)


def child_name(value):
    if not isinstance(value, str) or not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9_.-]{0,180}", value):
        fail("Invalid release filename")
    return value


def stage_path(root, stage):
    if not re.fullmatch(r"\.pitcrew-linux-[0-9a-f]{32}", stage):
        fail("Invalid staging name")
    path = root / stage
    st = path.lstat()
    if not stat.S_ISDIR(st.st_mode) or st.st_uid != os.getuid() or stat.S_IMODE(st.st_mode) != 0o700:
        fail("Unsafe staging directory")
    return path


def check_file(path, digest, size):
    if type(size) is not int or not 0 <= size <= 1536 * 1024 * 1024:
        fail("Invalid file size")
    if not isinstance(digest, str) or not re.fullmatch(r"[0-9a-f]{64}", digest):
        fail("Invalid file digest")
    fd = os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK)
    with os.fdopen(fd, "rb") as source:
        st = os.fstat(source.fileno())
        if not stat.S_ISREG(st.st_mode) or st.st_size != size:
            fail("Published file type or length differs")
        if hashlib.file_digest(source, "sha256").hexdigest() != digest:
            fail("Published file digest differs")


def sync_dir(path):
    fd = os.open(path, os.O_DIRECTORY | os.O_RDONLY | os.O_NOFOLLOW)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)


def mysql(sql):
    env = os.environ.copy()
    env["MYSQL_PWD"] = (Path.home() / ".mysql/.root_password").read_text().strip()
    result = subprocess.run(
        ["docker", "exec", "-i", "-e", "MYSQL_PWD", "mysql_db", "mysql", "-u", "root",
         "--batch", "--skip-column-names", "--raw", "pitcrew"],
        input=sql, text=True, capture_output=True, env=env, timeout=45,
    )
    if result.returncode:
        fail("The channel database operation failed")
    return result.stdout.rstrip("\r\n")


def setting(value):
    if not isinstance(value, dict) or set(value) != {"exists", "hex"} or type(value["exists"]) is not bool:
        fail("Invalid channel state")
    encoded = value["hex"]
    if encoded is not None and (not isinstance(encoded, str) or len(encoded) > 2 * 1024 * 1024 or
                                not re.fullmatch(r"(?:[0-9a-fA-F]{2})*", encoded)):
        fail("Invalid channel bytes")
    if not value["exists"] and encoded is not None:
        fail("Invalid absent channel")
    return value


def sql_value(value):
    return "NULL" if value["hex"] is None else "CONVERT(UNHEX('%s') USING utf8mb4)" % value["hex"]


def channel_get():
    rows = mysql("SELECT COUNT(*), COALESCE(MAX(HEX(setting_value)), 'NULL') FROM system_settings "
                 "WHERE setting_key='linux_x64_signed_envelope_v1';\n").split("\t")
    if len(rows) != 2 or rows[0] not in ("0", "1"):
        fail("Unexpected channel database response")
    return setting({"exists": rows[0] == "1", "hex": None if rows[1] == "NULL" else rows[1].lower()})


def channel_cas(old, new):
    old, new = setting(old), setting(new)
    key = "setting_key='linux_x64_signed_envelope_v1'"
    if old["exists"]:
        compare = "setting_value IS NULL" if old["hex"] is None else "BINARY setting_value=UNHEX('%s')" % old["hex"]
        if new["exists"]:
            change = "UPDATE system_settings SET setting_value=%s WHERE %s AND %s AND @locked=1;" % (sql_value(new), key, compare)
        else:
            change = "DELETE FROM system_settings WHERE %s AND %s AND @locked=1;" % (key, compare)
    elif new["exists"]:
        change = ("INSERT INTO system_settings (setting_key,setting_value) SELECT 'linux_x64_signed_envelope_v1',%s "
                  "WHERE @locked=1 AND NOT EXISTS (SELECT 1 FROM system_settings WHERE %s);") % (sql_value(new), key)
    else:
        fail("No channel change requested")
    # The lock serializes publishers; comparison inside the DML also protects
    # against writers that do not honor that advisory lock.
    result = mysql("SET @locked=GET_LOCK('pitcrew-linux-release',15);\nSTART TRANSACTION;\n" + change +
                   "\nSET @changed=ROW_COUNT();\nCOMMIT;\nSELECT @locked,@changed;\n"
                   "DO RELEASE_LOCK('pitcrew-linux-release');\n")
    return {"changed": result == "1\t1"}


def main():
    operation = sys.argv[1]
    if operation == "upload":
        root = Path(sys.argv[2]).expanduser()
        stage = stage_path(root, sys.argv[3])
        name, digest, size = child_name(sys.argv[4]), sys.argv[5], int(sys.argv[6])
        if size < 0 or size > 1536 * 1024 * 1024 or not re.fullmatch(r"[0-9a-f]{64}", digest):
            fail("Invalid upload limits")
        path = stage / name
        actual = hashlib.sha256()
        total = 0
        with path.open("xb") as output:
            while total <= size:
                block = sys.stdin.buffer.read(min(1024 * 1024, size + 1 - total))
                if not block:
                    break
                total += len(block)
                actual.update(block)
                output.write(block)
            if total != size or actual.hexdigest() != digest:
                fail("Uploaded bytes differ")
            os.fchmod(output.fileno(), 0o644)
            output.flush()
            os.fsync(output.fileno())
        sync_dir(stage)
        result = {"uploaded": True}
    else:
        request = json.load(sys.stdin)
        if operation in ("begin", "commit", "cleanup"):
            root = Path(request["root"]).expanduser()
            if not root.is_dir() or root.is_symlink():
                fail("Download root is missing or linked")
            stage = request["stage"]
            if not re.fullmatch(r"\.pitcrew-linux-[0-9a-f]{32}", stage):
                fail("Invalid staging name")
            if operation == "begin":
                (root / stage).mkdir(mode=0o700)
                sync_dir(root)
                result = {"created": True}
            elif operation == "cleanup":
                path = root / stage
                if path.exists():
                    shutil.rmtree(stage_path(root, stage))
                    sync_dir(root)
                result = {"cleaned": True}
            else:
                path = stage_path(root, stage)
                for item in request["files"]:
                    name = child_name(item["name"])
                    check_file(path / name, item["sha256"], item["size"])
                    try:
                        os.link(path / name, root / name, follow_symlinks=False)
                    except FileExistsError:
                        # Retry may reuse identical bytes, never replace a file/link.
                        check_file(root / name, item["sha256"], item["size"])
                sync_dir(root)
                result = {"published": True}
        elif operation == "channel-get":
            result = channel_get()
        elif operation == "channel-cas":
            result = channel_cas(request["old"], request["new"])
        else:
            fail("Unknown remote operation")
    print(json.dumps(result, separators=(",", ":")))


if __name__ == "__main__":
    try:
        main()
    except Exception:
        # Never echo credential errors, SQL input, or stored DB contents.
        print("Linux release remote operation failed.", file=sys.stderr)
        raise SystemExit(1)
