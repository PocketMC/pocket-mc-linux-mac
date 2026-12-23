#!/usr/bin/env python3
"""Create canonical unsigned PocketMC desktop updater metadata from local release artifacts.
No network, signing keys, publishers, Git commands, or uploads are used.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import sys

REPOSITORY = "PocketMC/pocket-mc-linux-mac"
MAX_BYTES = 1024 ** 3
ASSETS = {"linux-x64": "tar.gz", "linux-arm64": "tar.gz", "osx-x64": "dmg", "osx-arm64": "dmg"}
NAME = "pocketmc-update-v1.json"


def manifest(tag, directory):
    if not re.fullmatch(r"v?[0-9]{1,5}(\.[0-9]{1,5}){2,3}([+-][A-Za-z0-9][A-Za-z0-9.+-]{0,63})?", tag):
        raise ValueError("Expected the exact release tag, e.g. v1.2.3.4.")
    items = []
    for rid, ext in sorted(ASSETS.items()):
        name = f"PocketMC-{rid}.{ext}"
        p = directory / name
        if p.is_symlink() or not p.is_file():
            raise ValueError("Missing or linked release asset: " + name)
        h, size = hashlib.sha256(), 0
        with p.open("rb") as f:
            recorded = os.fstat(f.fileno())
            if not 0 < recorded.st_size <= MAX_BYTES:
                raise ValueError("Asset is empty or exceeds 1 GiB: " + name)
            for block in iter(lambda: f.read(1024 * 1024), b""):
                h.update(block); size += len(block)
                if size > MAX_BYTES: raise ValueError("Asset grew beyond 1 GiB: " + name)
            if size != recorded.st_size or os.fstat(f.fileno()).st_mtime_ns != recorded.st_mtime_ns:
                raise ValueError("Asset changed while reading: " + name)
        items.append({"rid": rid, "name": name, "size": size, "sha256": h.hexdigest()})
    doc = {"schema": 1, "tag": tag, "repository": REPOSITORY, "assets": items}
    return (json.dumps(doc, sort_keys=True, separators=(",", ":"), ensure_ascii=True) + "\n").encode("ascii")


def main():
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("tag", help="Exact Git release tag, not the name of a branch.")
    ap.add_argument("artifacts", type=Path, help="Directory containing all four final TAR/DMG assets.")
    ap.add_argument("--out", type=Path, help="Destination file (default: ARTIFACTS/pocketmc-update-v1.json). Existing files are never replaced.")
    a = ap.parse_args()
    output = a.out or a.artifacts / NAME
    try:
        content = manifest(a.tag, a.artifacts)
        with output.open("xb") as f: f.write(content)
    except (OSError, ValueError) as e:
        ap.exit(1, f"Manifest was not generated: {e}\n")
    print(f"Wrote unsigned {output}. Sign these exact bytes externally; nothing has been published.")


if __name__ == "__main__":
    main()
