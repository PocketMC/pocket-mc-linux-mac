#!/usr/bin/env bash
# The application MUST verify the signed release manifest and new version before
# calling apply. A digest alone does not prove who signed or published an update.
# No networking, sudo, package-manager writes, process killing or relaunch.
set -eu
case "$(uname -s)" in Linux) ;; *) echo 'Automatic apply is available only for managed per-user Linux TAR installs; use the platform installer.' >&2; exit 2;; esac
[[ -x /usr/bin/python3 ]] || { echo 'Automatic updates need the distribution Python 3 runtime; use the manual installer.' >&2; exit 2; }
exec /usr/bin/python3 -I -S - "$@" <<'PY'
import fcntl, hashlib, json, os, platform, re, shutil, stat, sys, tarfile, tempfile
from pathlib import Path, PurePosixPath

class Refusal(Exception): pass
def require(ok, message):
    if not ok: raise Refusal(message)

def regular_owned(p):
    st=p.lstat(); return stat.S_ISREG(st.st_mode) and st.st_uid == os.geteuid() and not (st.st_mode & 0o022)
def owned_dir(p):
    st=p.lstat()
    return stat.S_ISDIR(st.st_mode) and st.st_uid == os.geteuid() and not (st.st_mode & 0o022)
def digest(p):
    h=hashlib.sha256()
    with p.open("rb") as src:
        while True:
            chunk=src.read(1024*1024)
            if not chunk: break
            h.update(chunk)
    return h.hexdigest()
def syncdir(p):
    fd=os.open(p,os.O_RDONLY|os.O_DIRECTORY)
    try: os.fsync(fd)
    finally: os.close(fd)
def write_new(p,data):
    with p.open("xb") as out:
        os.fchmod(out.fileno(),0o600); out.write(data); out.flush(); os.fsync(out.fileno())
def payload(slug, releases):
    require(isinstance(slug,str) and re.fullmatch(r"build\.[A-Za-z0-9_-]{6,24}",slug),"Unsupported installation: expected a managed per-user TAR payload.")
    p=releases/slug; exe=p/"PocketMC.App"; manifest=p/".pocketmc-files"
    require(owned_dir(p) and regular_owned(exe) and os.access(exe,os.X_OK) and regular_owned(manifest),"Unrecognized or modified managed installation.")
    require(manifest.stat().st_size <= 16*1024*1024 and b"./PocketMC.App" in manifest.read_bytes().split(b"\0"),"Missing PocketMC installer manifest.")
    return exe

def switch(launcher, previous, target):
    require(launcher.is_symlink() and os.readlink(launcher)==str(previous),"Launcher changed concurrently; no switch performed.")
    with tempfile.TemporaryDirectory(dir=launcher.parent,prefix=".pocketmc-switch.") as t:
        new=Path(t)/"launcher"; new.symlink_to(target)
        os.replace(new, launcher)
    syncdir(launcher.parent)

def extract_checked(archive, stage):
    reserved={".pocketmc-files",".pocketmc-update.json"}
    files=[]; seen=set(); total=0
    with tarfile.open(archive,"r:gz") as tar:
        for number,m in enumerate(tar):
            require(number<60000,"Archive has too many entries.")
            name=m.name
            while name.startswith("./"): name=name[2:]
            if name in (".","") and m.isdir(): continue
            require(name and not name.startswith("/") and not any(ord(c)<32 or c=="\\" for c in name) and len(name)<2048,"Unsafe archive path.")
            rel=PurePosixPath(name); parts=rel.parts
            require(parts and not any(v in ("..",".") or v in reserved for v in parts),"Unsafe or reserved archive entry.")
            normal=str(rel)
            require(normal not in seen,"Duplicate archive entry.")
            seen.add(normal); dest=stage.joinpath(*parts)
            if m.isdir():
                dest.mkdir(parents=True,exist_ok=True); continue
            require(m.isfile() and not m.issparse() and 0<=m.size<=1024**3,"Unsupported archive file type or size.")
            total+=m.size; require(total<=2*1024**3,"Expanded update exceeds size limit.")
            dest.parent.mkdir(parents=True,exist_ok=True)
            with tar.extractfile(m) as inp, dest.open("xb") as out:
                shutil.copyfileobj(inp,out,1024*1024)
                os.fchmod(out.fileno(),0o755 if m.mode&0o111 else 0o644)
                out.flush(); os.fsync(out.fileno())
            files.append("./"+normal)
    exe=stage/"PocketMC.App"
    require("./PocketMC.App" in files and os.access(exe,os.X_OK),"Archive lacks an executable PocketMC.App.")
    with exe.open("rb") as f: hdr=f.read(64)
    machine={"x86_64":62,"amd64":62,"aarch64":183,"arm64":183}.get(platform.machine().lower())
    require(machine and len(hdr)==64 and hdr[:6]==b"\x7fELF\x02\x01" and int.from_bytes(hdr[18:20],"little")==machine,"Update CPU or executable format does not match this device.")
    for directory, _dirs, _names in os.walk(stage,topdown=False): syncdir(Path(directory))
    return files

def main(args):
    require(os.geteuid()!=0,"Refusing a system-wide or privileged update.")
    require((len(args)==5 and args[0]=="apply") or (len(args)==2 and args[0]=="rollback"),"Usage: apply ARCHIVE SHA256 TAG CURRENT_EXECUTABLE or rollback CURRENT_EXECUTABLE.")
    home=Path.home().resolve(); local=home/".local"; share=local/"share"; base=share/"pocketmc"; releases=base/"releases"; bin_dir=local/"bin"; launcher=bin_dir/"pocketmc"
    require(all(owned_dir(p) for p in (home,local,share,base,releases,bin_dir)),"Automatic apply only supports a private, user-owned TAR installation.")
    tx=base/".pocketmc-updates"
    tx.mkdir(mode=0o700,exist_ok=True); require(owned_dir(tx) and (tx.stat().st_mode&0o077)==0,"Unsafe updater state directory.")
    lockpath=tx/"lock"; fd=os.open(lockpath,os.O_CREAT|os.O_RDWR|os.O_NOFOLLOW,0o600)
    with os.fdopen(fd,"r+b") as lock:
        require(regular_owned(lockpath),"Unsafe updater lock file.")
        try: fcntl.flock(lock,fcntl.LOCK_EX|fcntl.LOCK_NB)
        except BlockingIOError: raise Refusal("An update is already in progress.")
        require(launcher.is_symlink(),"Unsupported installation: no managed user launcher.")
        raw=os.readlink(launcher); prev=Path(raw)
        require(raw==str(prev) and prev.is_absolute() and prev.parent.parent==releases and prev.name=="PocketMC.App","Unsupported launcher target.")
        old=payload(prev.parent.name,releases)
        given=Path(args[-1])
        require(given.is_absolute() and (given==old or given==launcher),"This is not the active installation; restart PocketMC from its launcher.")
        if args[0]=="rollback":
            state=old.parent/".pocketmc-update.json"
            require(state.is_file() and regular_owned(state) and state.stat().st_size<4096,"No managed rollback target for this version.")
            meta=json.loads(state.read_text()); target=payload(meta["previous"],releases)
            require(target!=old and digest(target)==meta["previousSha256"],"Previous executable changed; refusing rollback.")
            switch(launcher,old,target); print("Previous PocketMC version restored. Restart PocketMC when ready."); return
        archive,expected,tag=args[1:4]
        require(re.fullmatch("[0-9a-f]{64}",expected) is not None and re.fullmatch(r"v?[0-9]{1,5}(\.[0-9]{1,5}){2,3}([+-][A-Za-z0-9][A-Za-z0-9.+-]{0,63})?",tag) is not None,"Invalid release metadata.")
        require(os.path.isabs(archive),"Staged archive path must be absolute.")
        # Pin one local byte stream in a private temporary file before parsing:
        # replacing the caller's path after validation cannot change installed bytes.
        with tempfile.TemporaryDirectory(dir=tx,prefix="verify.") as temp:
            verified=Path(temp)/"update.tgz"
            afd=os.open(archive,os.O_RDONLY|os.O_NOFOLLOW|os.O_NONBLOCK)
            with os.fdopen(afd,"rb") as src, verified.open("xb") as out:
                st=os.fstat(src.fileno()); require(stat.S_ISREG(st.st_mode) and 0<st.st_size<=1024**3,"Expected an ordinary staged archive under 1 GiB.")
                h=hashlib.sha256(); length=0
                while True:
                    chunk=src.read(1024*1024)
                    if not chunk: break
                    length+=len(chunk); require(length<=1024**3,"Archive too large."); out.write(chunk); h.update(chunk)
                require(length==st.st_size and h.hexdigest()==expected,"Archive checksum mismatch; current app is unchanged.")
            stage=Path(tempfile.mkdtemp(dir=releases,prefix="build."))
            next_exe=stage/"PocketMC.App"
            try:
                files=extract_checked(verified,stage)
                state={"tag":tag,"previous":old.parent.name,"previousSha256":digest(old)}
                write_new(stage/".pocketmc-update.json",json.dumps(state).encode("utf8"))
                files.append("./.pocketmc-update.json")
                write_new(stage/".pocketmc-files",b"".join(os.fsencode(n)+b"\0" for n in files))
                syncdir(stage); syncdir(releases); switch(launcher,old,next_exe)
            finally:
                if not launcher.is_symlink() or os.readlink(launcher)!=str(next_exe): shutil.rmtree(stage)
    print("Update installed. Restart PocketMC when ready; your previous version is retained.")
try: main(sys.argv[1:])
except Refusal as e: print(str(e),file=sys.stderr); sys.exit(2)
except (OSError,ValueError,KeyError,TypeError,tarfile.TarError,EOFError) as e:
    print("Unable to complete the managed update. Check the installer location, archive, and free disk space.",file=sys.stderr); sys.exit(1)
PY
