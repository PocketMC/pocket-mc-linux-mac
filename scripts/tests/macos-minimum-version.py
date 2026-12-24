#!/usr/bin/env python3
# Load-command fixture contract. Only real Mac hardware/tooling can validate the resulting bundle.
import importlib.util
from pathlib import Path
import unittest
from unittest.mock import patch, call
from tempfile import TemporaryDirectory
import subprocess
path=Path(__file__).resolve().parents[1]/"macos-minimum-version.py"
spec=importlib.util.spec_from_file_location("floor",path); module=importlib.util.module_from_spec(spec); spec.loader.exec_module(module)
class Floor(unittest.TestCase):
    def test_new_legacy_numeric_and_specific_cpu_targets(self):
        output="""
Load command 3
      cmd LC_BUILD_VERSION
  cmdsize 32
 platform MACOS
    minos 13.4
      sdk 15.3
Load command 4
      cmd LC_VERSION_MIN_MACOSX
  cmdsize 16
  version 11.0
      sdk 12.0
"""
        self.assertEqual([(13,4,0),(11,0,0)],module.versions(output))
        self.assertEqual([(13,4,0)],module.versions(output.split("Load command 4")[0].replace("MACOS","1")))
        self.assertEqual([(11,0,0)],module.versions(output.replace("platform MACOS","platform IOS")))
        with self.assertRaises(ValueError): module.versions(output.split("Load command 4")[0].replace("platform MACOS","platform IOS"))
        with self.assertRaises(ValueError): module.versions(output.replace("minos 13.4","minos unknown"))
    def test_inspect_uses_file_first_lipo_verify_arch_for_each_slice(self):
        with TemporaryDirectory() as tmp:
            root=Path(tmp)
            app=root/"PocketMC.App"
            library=root/"native.dylib"
            for binary in (app,library):
                binary.write_bytes(bytes.fromhex("cffaedfe"))
            (root/"notes.txt").write_text("not a Mach-O")
            output="Load command 0\n cmd LC_BUILD_VERSION\n platform MACOS\n minos 12.0\n"
            for arch in ("arm64","x86_64"):
                with patch.object(module.subprocess,"run") as verify, patch.object(module.subprocess,"check_output",return_value=output) as inspect:
                    self.assertEqual("12.0",module.inspect(root,arch))
                    self.assertEqual([
                        call(["/usr/bin/lipo",str(app),"-verify_arch",arch],check=True,capture_output=True),
                        call(["/usr/bin/lipo",str(library),"-verify_arch",arch],check=True,capture_output=True)
                    ],verify.call_args_list)
                    self.assertEqual(2,inspect.call_count)
            with patch.object(module.subprocess,"run",side_effect=subprocess.CalledProcessError(1,"lipo")), patch.object(module.subprocess,"check_output") as inspect:
                with self.assertRaises(subprocess.CalledProcessError):
                    module.inspect(root,"arm64")
                inspect.assert_not_called()
if __name__=="__main__": unittest.main()
