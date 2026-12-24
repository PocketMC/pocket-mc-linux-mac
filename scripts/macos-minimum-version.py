#!/usr/bin/env python3
"""Print the highest technical macOS deployment target in the final Mach-O payload.
This reports the linker floor for one CPU; it is not a support or testing claim.
"""
from pathlib import Path
import argparse
import re
import subprocess
import sys
MACHO = {bytes.fromhex(h) for h in ("feedface","cefaedfe","feedfacf","cffaedfe","cafebabe","bebafeca","cafebabf","bfbafeca")}

def versions(output):
    found = []
    for command in re.split(r"(?m)^\s*Load command [0-9]+\s*$", output):
        def field(key):
            match = re.search(r"(?m)^\s*"+key+r"\s+([^\s]+)\s*$",command)
            return match.group(1) if match else ""
        cmd = field("cmd")
        if cmd == "LC_VERSION_MIN_MACOSX":
            v=field("version")
        elif cmd == "LC_BUILD_VERSION" and field("platform").lower() in ("1","macos","macosx"):
            v=field("minos")
        else: continue
        if not re.fullmatch(r"[0-9]+(\.[0-9]+){1,2}",v):
            raise ValueError("Invalid macOS deployment target.")
        parts=tuple(map(int,v.split(".")))
        found.append((parts+(0,0,0))[:3])
    if not found: raise ValueError("No macOS deployment target in the requested CPU slice.")
    return found

def inspect(root, arch):
    if not (root/"PocketMC.App").is_file(): raise ValueError("Published executable not found.")
    floors=[]
    for p in sorted(root.rglob("*")):
        if p.is_symlink() or not p.is_file(): continue
        with p.open("rb") as f: magic=f.read(4)
        if magic not in MACHO: continue
        subprocess.run(["/usr/bin/lipo","-verify_arch",arch,str(p)],check=True,capture_output=True)
        text=subprocess.check_output(["/usr/bin/otool","-arch",arch,"-l",str(p)],text=True)
        try: floors.extend(versions(text))
        except ValueError as e: raise ValueError(f"{p.name}: {e}") from e
    if not floors: raise ValueError("No native Mach-O files found in publish.")
    major,minor,patch=max(floors)
    return f"{major}.{minor}" + (f".{patch}" if patch else "")

if __name__=="__main__":
    parser=argparse.ArgumentParser(description=__doc__);parser.add_argument("arch", choices=["x86_64","arm64"]);parser.add_argument("publish",type=Path)
    a=parser.parse_args()
    try: print(inspect(a.publish.resolve(),a.arch))
    except (OSError,ValueError,subprocess.SubprocessError) as e: parser.exit(1,f"Unable to establish macOS deployment target: {e}\n")
