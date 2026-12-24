# Desktop updates: what is supported, and who is trusted

Opening the official Releases page and installing a package manually is always
available. The previously published Linux/macOS v1.0.4.0 did **not** contain
this new verification/apply path. Give those users a normal first install/upgrade;
do not promise that an older app will automatically migrate itself.

| Installation | In-app behavior of a build with a configured publisher key |
| --- | --- |
| Linux per-user script install, x64/arm64 | Prepare a signed TAR; confirm Apply with all servers stopped. Next launch uses the new binary. Roll Back reselects the retained previous executable. Both use the existing launcher, home and data root. Requires system Python 3. |
| Linux DEB, system-wide TAR, or manually extracted TAR | Use the distribution package/installer. The helper refuses unfamiliar paths, system scope and sudo. No automatic installation is claimed. |
| Intel/Apple Silicon macOS | A DMG can be downloaded and verified against the publisher manifest. Install the bundle manually in Finder. There is no in-app macOS replacement/rollback; Gatekeeper, Developer ID and notarization are independent. |
| No publisher PEM embedded, missing manifest/signature, wrong or old release | No trusted in-app installation. The official Releases page remains available. Never accept a key supplied by the candidate, switch off validation, or treat a checksum as authorship. |

## Maintainer checklist (no automatic publishing)

1. Build each platform's final package from the reviewed commit. Include
   `-p:PocketMCUpdatePublicKeyFile=/absolute/path/to/publisher-public.pem` when
   building the app. This must be the public part of the selected P-256 publisher
   key; the private key does **not** belong in builds, repositories or logs.
   A new trust key requires a staged migration of existing installs; swapping
   keys on the feed does not change what an installed app trusts.
2. Test final installers on their actual OS/CPU first. Pick a **newer** release
   tag, and put the final, unmodified `PocketMC-linux-{x64,arm64}.tar.gz` and
   `PocketMC-osx-{x64,arm64}.dmg` files in one local directory. The ZIP and
   DEB remain manual downloads and are not signed-update manifest entries.
3. Generate and inspect the deterministic unsigned manifest; this command reads
   local files only. It refuses missing assets, symlinks, empty files, existing
   output, and assets larger than the client's 1 GiB bound.

   ```sh
   python3 scripts/build-update-manifest.py v1.2.3.4 ./artifacts
   ```

4. In the owner's approved signing environment, sign the exact manifest bytes,
   including the final newline. Use standard ECDSA P-256/SHA-256; the client
   expects a **binary DER signature**, not a Base64 string. An example for
   an existing file-based signer is below. The environment variables are local
   file **paths**, not key contents. Do not share the private key or passphrase.

   ```sh
   openssl dgst -sha256 -sign "$PUBLISHER_KEY_PATH" \
     -out artifacts/pocketmc-update-v1.json.sig artifacts/pocketmc-update-v1.json
   openssl dgst -sha256 -verify "$PUBLISHER_PUBLIC_KEY_PATH" \
     -signature artifacts/pocketmc-update-v1.json.sig artifacts/pocketmc-update-v1.json
   ```

5. Test a key-enabled *prior* build against an isolated/staging release source.
   Check prepare + manual consent, stopped-server requirement, real restart,
   same worlds/settings, stale/tampered callbacks refused, and rollback. Only
   when approved, attach the **exact** four final packages, exact manifest, and
   exact detached signature to that tag in PocketMC/pocket-mc-linux-mac.
   A change to the packages or JSON requires rebuilding the manifest, re-signing
   and repeating verification. These docs do not publish, configure, or rotate
   any production secrets. Without that signing and native evidence, do not
   announce production automatic upgrades.

For local contract and previous-release checks, see [port acceptance](port-acceptance.md).

To rehearse the same verifier and embedded Linux apply/rollback helper against real build bytes,
set the following **local test file paths** (not secrets) before running the xUnit test:
`POCKETMC_QA_LINUX_CANDIDATE_TAR` (up to 256 MiB), `POCKETMC_QA_LINUX_CANDIDATE_EXE`
(the executable from the same publish directory), and `POCKETMC_QA_LINUX_PREVIOUS_EXE`
(the executable extracted from the chosen older release). Then run
`dotnet test PocketMC.sln -c Release --filter FullyQualifiedName~DesktopSignedUpgradeEndToEndTests`.
The fixture creates a disposable publisher key and HOME, uses local HTTP test responses, and
checks the actual promoted and restored executables against both inputs. It does not test
a production signing key, upgrade support in a legacy binary, or restart a running game.
