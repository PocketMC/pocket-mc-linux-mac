# Linux/macOS port acceptance: measure behavior, not file counts

Reference: Windows master `34a6c38`; port starts at Linux/macOS main `fd79566`.
These are acceptance cases, **not claims that the cases have passed**. Run in an isolated
account with a disposable data root. Record commit, actual OS version, CPU, package,
commands/UI path, fixture, result, and evidence. Retries don't erase failures.

| Area | Real entry point and required evidence |
| --- | --- |
| Installation | On each supported OS/CPU, install actual published candidate (Linux TAR & DEB; macOS ZIP & DMG), launch from menu/Finder, finish root picker, relaunch, and open a real server profile. Compare to direct CLI launch. Record OS security prompts honestly. |
| Upgrade/data | Start from previously shipped v1.0.4.0, create a disposable custom root, settings, world, and backup. Install candidate using the same method. Confirm original contents, instance IDs, settings, startup and backup restore. Repeat with cancelled/corrupt downloads: previous app and data must still work. |
| UI parity | First-run, empty/populated dashboard, New Instance, Settings, Console, Players, Backups, Marketplace, Runtimes, Network, Ports Map and Remote Control: capture meaningful before/after screenshots and exercise navigation, selected instance retention, loading/empty/error states, keyboard navigation, scrolling on small windows and light/dark themes. A screenshot without a functioning command is not parity. |
| Game engines | For every engine Windows actually lists, inspect capability on target OS/CPU. Create, import, launch, connect client, send a console command, gracefully stop, restart, detect occupied ports, and verify no orphaned processes. Repeat Java 8/11/17/21/25 selection. No server binary on platform? Present actionable unsupported state before download and record limitation, not a pass. |
| Server management | Save/change config and MOTD, manage player list, schedule then cancel restart, view CPU/RAM/live or stopped logs. Verify game client and persisted config see changes after restarting. |
| Worlds/add-ons | Install/remove a compatible plugin, modpack, resource/data pack, and (if supported) Bedrock pack; confirm metadata and applied files, dependency prompts, failure cleanup, no overwrites of unrelated files. Import a world, take supported hot backup, restore offline and rejoin restored world. |
| Integrations | Pair local remote dashboard and revoke pairing; verify authorized operations and refusal after revocation. Test optional playit/Cloudflared and cloud backup using explicit opt-in, test accounts and isolated instances. Never label simulated providers/live third-party connections alike. |
| Packaging checks | Run `bash scripts/tests/packaging-contract.sh` on Debian. On macOS set `MAC_PUBLISH_DIR` to absolute path to a self-contained native publish, then run the same command. Script checks archive and launcher contracts; run interactive smoke tests above separately. |
| Release | Required status for each feature × platform: **pass**, **failed**, **not tested**, or **not supported with reason**. Gate actual releases on named exceptions and reviewer approval; no publishing or paid CI is part of a local run. |

Test Intel and Apple Silicon macOS separately; Linux x64 and ARM64 separately.
Building a RID on a different CPU is compilation evidence only, not a runtime test.
Linux distro support needs recorded distro/version and display system; an Ubuntu CI
run does not prove all distributions. Signed / notarized builds and in-app update
installation require independent end-to-end evidence. Keep world data and credentials
outside any uploaded traces, test fixtures or logs.

## Platform prerequisites

- Linux packages start with Debian 12/13 and Ubuntu 22.04/24.04 as **test targets**, not proven support. The DEB includes Avalonia's X11/font runtime dependencies, not development packages. Confirm package installation and actual GUI launch on a clean desktop for each claimed release ([Avalonia Linux packaging](https://docs.avaloniaui.net/docs/deployment/linux)).
- Both the original Windows project and the first cross-platform port target .NET 8. Microsoft's [support table](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core) lists 10 November 2026 as end of support. A self-contained binary carries this runtime; replacing a system SDK does not update the installed app. Retarget to a supported runtime, rerun the real package + game matrix, and reissue self-contained bundles before calling this a supported production release.
- Linux scripted install/upgrade/uninstall fixtures: `bash scripts/tests/install-preserves-data.sh`. This creates only a fake home and synthetic package. A real previous-release upgrade and native OS smoke are separate gates.

### Recheck an actual Linux x64 archive

In a disposable non-root Linux account, get the official previous Linux TAR and
verify its SHA-256 against the GitHub release asset metadata. Locally build
the candidate; use `bash scripts/tests/real-linux-upgrade.sh BASELINE.tar.gz CANDIDATE.tar.gz`.
The test reconstructs the old flat installation under a temporary home, resolves
the upgraded launcher to the candidate executable, compares settings/world/backup
bytes, and runs uninstall. This proves **installation/data layout**, not startup,
a real gameplay session, or the .deb package manager upgrade path.

### Debian and transactional Linux updater checks

`bash scripts/tests/deb-upgrade-unpack.sh PRIOR.deb NEWER-CANDIDATE.deb` checks the
actual .deb payload using a temporary tree; it distinguishes archive replacement
from a package-manager handoff. With fakeroot available it also exercises unpack
and removal against a private dpkg database. Neither test substitutes for a clean
APT dependency resolution and desktop smoke.

`bash scripts/tests/apply-desktop-update.sh` tests only the bundled helper for
managed **per-user Linux TAR installs**, with a disposable HOME. The app must
authenticate the release manifest with a trusted public key and ensure the release
is newer before calling the helper; a SHA-256 checksum alone is not authenticity.
The helper copies the archive to a private staging area, rechecks that checksum,
checks its paths/size/CPU, durably writes the new payload, and atomically switches
the existing launcher. It never kills servers or restarts the app. Rollback verifies
and reselects the exact previous executable. No sudo, network fetches, enabling
updates on system-wide/DEB installs, or changing a macOS trust setting. Linux needs
the system Python 3 runtime to use this helper; other installs use their platform
installer. Test the *whole* signed-update UI through the updater separately.


The macOS packager reads the selected CPU's deployment target from each native
Mach-O binary with `lipo` and `otool`, and uses the highest value in the app
plist. That number only describes what the build linked against; it is not a
claim that the app was tested there or that its .NET runtime is still serviced.
Record tested hardware and OS versions separately. See the
[.NET 8 supported OS history](https://github.com/dotnet/core/blob/main/release-notes/8.0/supported-os.md).


macOS version metadata: the displayed bundle version uses three numeric parts;
the full PocketMC tag (including the fourth maintenance component, if present)
is retained as `PocketMCReleaseVersion`. The distinct Apple build number comes
from the release workflow run number. For an offline release set
`POCKETMC_MACOS_BUILD_NUMBER` to the same increasing positive sequence on Intel
and Apple Silicon and compare against the last shipped bundle before signing.
If moving workflows/signing systems, preserve the sequence, not merely the tag.
See Apple's [marketing version](https://developer.apple.com/help/glossary/version-number/)
and [build version](https://developer.apple.com/documentation/bundleresources/information-property-list/cfbundleversion).
