#!/usr/bin/env python3
# Load-command fixture contract. Only real Mac hardware/tooling can validate the resulting bundle.
import importlib.util
from pathlib import Path
import unittest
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
if __name__=="__main__": unittest.main()
