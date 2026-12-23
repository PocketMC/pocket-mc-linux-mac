#!/usr/bin/env python3
import hashlib
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

TOOL = Path(__file__).resolve().parents[1] / "build-update-manifest.py"

class Contract(unittest.TestCase):
    def test_local_digest_matrix_and_failure_modes(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            names = ["PocketMC-linux-x64.tar.gz", "PocketMC-linux-arm64.tar.gz", "PocketMC-osx-x64.dmg", "PocketMC-osx-arm64.dmg"]
            for name in names: (root / name).write_bytes(name.encode())
            out = root / "result.json"
            def run(tag="v1.2.3.4"):
                return subprocess.run([sys.executable, str(TOOL), tag, str(root), "--out", str(out)], capture_output=True).returncode
            self.assertEqual(0,run())
            first = out.read_bytes()
            obj = json.loads(first)
            self.assertEqual(1,obj["schema"]); self.assertEqual("v1.2.3.4",obj["tag"])
            self.assertEqual("PocketMC/pocket-mc-linux-mac",obj["repository"])
            self.assertEqual(sorted(names),sorted(x["name"] for x in obj["assets"]))
            for x in obj["assets"]:
                self.assertEqual(len(x["name"]),x["size"])
                self.assertEqual(hashlib.sha256(x["name"].encode()).hexdigest(),x["sha256"])
            self.assertNotEqual(0,run()); self.assertEqual(first,out.read_bytes())
            out.unlink(); self.assertEqual(0,run()); self.assertEqual(first,out.read_bytes())
            out.unlink()
            self.assertNotEqual(0,run("../../main")); self.assertFalse(out.exists())
            item=root/names[-1]; item.unlink(); self.assertNotEqual(0,run()); self.assertFalse(out.exists())
            item.symlink_to(root/names[0]); self.assertNotEqual(0,run()); self.assertFalse(out.exists())
            item.unlink(); item.write_bytes(b""); self.assertNotEqual(0,run()); self.assertFalse(out.exists())

if __name__ == "__main__": unittest.main()
