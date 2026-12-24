# Remote access, backup accounts and optional usage reports

Start with **Remote Control → Local network only**. A computer or phone on the same network can use the URL shown on the desktop. The dashboard is off by default. For a public link, set an owner password, leave authentication on, and select a provider.

- **Cloudflare Quick Tunnel:** creates a temporary HTTPS URL. Reconnecting on app launch is a separate, off-by-default choice. The URL can change.
- **Playit game tunnels:** **Internet Tunnels → Connect** starts the paired agent and its configured routes. Linking an account alone does not opt it into starting with PocketMC. “Reconnect my game tunnels” only controls that agent, not the admin dashboard.
- **Playit Premium HTTPS dashboard:** first connect the game agent, then select Playit HTTPS in Remote Control. PocketMC creates or reuses a *dedicated* route called `pocketmc-remote-control` for the paired agent and loopback dashboard port. An ordinary Java/Bedrock tunnel is not the dashboard URL. Closing Remote Control disables only its dedicated route, not your game tunnels. If Playit cannot confirm a disconnect, check that route in Playit before reopening LAN without a password.
- **Dashboard operators:** use Users & Permissions to assign specific servers and actions. The owner’s global switches also apply. Removing an operator invalidates that account's dashboard sessions. The full file manager remains restricted to a signed-in owner. With an explicit grant, an operator can create, edit and delete .txt/.md notes for assigned servers under PocketMCNotes (64 KiB per note, 100 notes per server), not game files or executables. This is intentionally narrower than the Windows operator file manager. An incomplete file transfer never replaces the existing game file. Large uploads are split in the browser with per-file progress; the limit is 500 MiB per file.
- **Cloud backups:** Google Drive and Dropbox return to a loopback callback on the desktop which initiated sign-in. OneDrive uses MSAL and the linked account. On a computer with several Microsoft accounts, confirm the backup destination after signing in. Unrecognized or expired credentials mean reconnect, not switch destinations automatically.

**Settings backups:** Exported JSON is not encrypted. Credentials are excluded by default. Select a credential category individually only to migrate it to a trusted device; never post that backup in support threads. PocketMC creates backup files with owner-only permissions on Unix.

## Usage statistics

Usage reporting is **off by default**. Older profiles with the old default-checked toggle do not send anything without a new explicit choice. When you turn it on and save in Settings, PocketMC sends a random per-installation ID, app version and OS, open/closed state, the number and engine types of running servers, and server create/delete events to PocketMC’s telemetry proxy. It sends no hardware ID, player identifiers, paths, names, account information or logs. The network service sees a connection IP and may infer country using its proxy. The app never queries a geolocation service.

Changing the setting back to off and saving stops future reports, discards the local ID, and prevents queued events from being used if you opt in again. It does not request deletion of previously submitted server-side reports.

## What still requires real devices or accounts

Linux tests use loopback HTTP, a simulated provider, temporary profiles, and fake telemetry transport. They do not prove real Playit Premium provisioning, third-party account sign-in/backup/revoke, a second device joining a published game server, macOS Gatekeeper/Keychain or native execution on both Mac architectures. Rehearse with a disposable world and a test-owned cloud account. Do not share account tokens, provider claim codes, or production backup archives in bug reports.

### Discord association
Join the PocketMC Discord and use the bot’s `/link` command. The desktop client asks you to confirm the recipient’s numeric Discord ID and the PocketMC bot host before it requests the role. A first-launch link or native macOS activation can show this prompt. A second Linux process forwards only the page name (never the private link); paste the bot link into the masked field on Remote Control instead.

Dashboard DMs are a separate opt-in after linking. Forget link stops future DMs from this device; it does not remove your Discord role. New link tokens use the platform credential store and are not in exported settings. Reconnect old imported links on the new device. Only the two bot origins shipped in `pocketmc.yml` are recognized; redirects and external origins are not followed. Offline tests use a fake publisher. Verifying the real Discord role and a real dashboard DM on each shipped desktop platform requires an explicitly authorized test account.
