# PocketMC UI/UX Visual & Behavioral Verification Report

This is a design inventory and a reproducible smoke-test guide, not a native macOS/Linux visual sign-off. A matching page name or passing view-model test does not prove that a person can use a control. The original Windows reference for this review is `PocketMC/pocket-mc-windows@34a6c38`.

## Reproduce the desktop UI smoke

From the repository root with the SDK required by the current project files:

```sh
dotnet run --project scripts/tests/ui-smoke/UiSmoke.csproj -- /tmp/pocketmc-frames
```

This opens the production Avalonia MainWindow with real DI, local instance storage and a disposable settings directory; it drives the dashboard and Settings under the off-screen Skia renderer. It does **not** start Minecraft or sign in to providers. Check its exit status, not just whether PNGs exist. Omit the final path to run without writing images.

- `dashboard-en.png` and `dashboard-show-all.png`: the same demo profile with its archived server hidden, then shown by clicking **Show All**.
- `settings-zh-CN.png` and `dashboard-zh-CN.png`: the same shell after changing the saved language without restarting.
- Clipboard ownership, OS-native file/folder pickers, screen-reader labels and focus order, actual Linux/X11/Wayland compositors and macOS Retina/window controls still need native-host verification. Off-screen PNGs are not evidence for those.
- Compare actual device captures with `docs/assets/screenshots/screenshot-dashboard.png` in the pinned Windows repository. Follow the same route with one running/stopped server, default and reduced sizes, a second display where available, and a keyboard-only pass.


## Screen and dialog matrix

```sh
dotnet run --project scripts/tests/ui-smoke/UiSmoke.csproj -- --matrix --dialogs /tmp/pocketmc-frames
# To reproduce one layout in a fresh process (not a substitute for repeated navigation):
POCKETMC_UI_CASE=Dark-200 dotnet run --project scripts/tests/ui-smoke/UiSmoke.csproj -- --matrix /tmp/pocketmc-frames-single
```

- Six routes: Dashboard, Create Server, Console, Server Settings, App Settings and Remote Control. Each runs at 100%, 150% and 200% in Light and Dark at a 1160×760 window. The runner uses the production navigation commands, checks the expected actual view, saves a frame, then scrolls each relevant viewport and verifies pointer hit-testing of enabled, currently realized buttons, toggles, combo boxes, text inputs and sliders. It clicks **World & Files** and checks a seeded world. Screens with collapsed sections, advanced options, native pickers, other engines or a running server have additional controls that this matrix does not exercise.
- The three app-owned dialog scenarios are confirmation, add-on dependency selection and settings-backup export. The runner checks actual content scaling and scrollable controls and clicks **Cancel** without executing a destructive action.
- Both in six isolated runs and on a continuous single-session navigation loop, 36 route/theme/zoom combinations rendered; all 36 primary targets and 810 realized-control observations were reachable. These are repeated observations on a stopped test server, **not** 810 different product features. The three modal scenarios passed in all 18 combinations. A previously reproduced freeze on the second Console → Server Settings navigation was caused by conflicting Bedrock pack filter radio groups across page instances. The one-process matrix is its regression test; an isolated pass is not sufficient.
- The port editor is exercised with real key input and both spinner buttons, without enabling the service. At each scale/theme, **49152** and **65535** fit in the visible 84-unit text viewport with zero horizontal scroll (the previous 38-unit viewport clipped the first digit). Both Remote tab text lines and the Settings **Discard** and **Save Changes** actions were centered within one logical unit; explicit navigation rows retain leading alignment. The runner also writes a close inspection frame (`remote-port-<theme>-<zoom>.png`).
- Windows visual references (pinned above, under `docs/assets/screenshots/`): `screenshot-dashboard.png`, `server-settings.png`, `screenshot-console.png`, `app-settings.png`, `remote-control.png`. The port retains the card actions, navigation/section hierarchy, world preview, settings groups and remote permissions. The responsive console toolbar wraps and the create wizard now separates the title and import/preset actions. The Windows console image has a live server and AI results; this fixture does not. The Windows repo does not supply a screenshot named for the create wizard; its source layout, not a made-up reference image, was used. System chrome, fonts, wallpaper and custom accent differ; this is not a pixel-match claim.
- Native macOS and desktop Linux on real window systems still need a screen-reader/keyboard-only pass and physical DPI, file picker, input-method, wallpaper and tray checks. This matrix is not a substitute for them.

---

## 1. Design System & Theme Token Parity

### Colors & Brushes
- **Card Background (Dark):** `#1E1E24` mapped to `CardBackgroundFillColorDefaultBrush` and `CardBackgroundBrush`.
- **Card Background (Secondary):** `#252528` mapped to `CardBackgroundFillColorSecondaryBrush`.
- **Card Stroke:** `#2D2D30` mapped to `CardStrokeColorDefaultBrush` and `CardBorderBrush`.
- **Controls & Inputs:** `#2A2A30` mapped to `ControlFillColorSecondaryBrush` and `InputBackgroundBrush`.
- **Primary Text:** `#F4F4F7` mapped to `TextFillColorPrimaryBrush` and `TextPrimaryBrush`.
- **Secondary Text:** `#A1A1AA` mapped to `TextFillColorSecondaryBrush` and `TextSecondaryBrush`.
- **Tertiary Text:** `#71717A` mapped to `TextFillColorTertiaryBrush` and `TextMutedBrush`.
- **Accent System:** Registered dynamic keys `AccentBrush`, `AccentPrimaryBrush`, `AccentFillColorDefaultBrush`, and `AccentTextFillColorPrimaryBrush` updated on custom/system palette change.
- **Accessible AI Action Style:** `Button.ai-action` provides `#0066D6` background, `#2A85FF` border, and high-contrast `#FFFFFF` text matching Windows `AiActionButtonStyle`.

---

## 2. Shell & Window Chrome Verification

- **Window Sizing & Backdrop:** `MinWidth="1024"`, `MinHeight="680"`, `Width="1160"`, `Height="760"`. Desktop working-area limits take precedence on smaller displays; wallpaper/tint layers approximate the Windows backdrop.
- **Top Update Banner:** Positioned at the top above the navigation rail. Displays indeterminate spinner, progress bar, status message, "Restart to update" primary button, and dismiss action.
- **Navigation Rail:** 224 logical units expanded, 56 collapsed.
  * Main Menu: Dashboard (Ctrl+1), Tunnel (Ctrl+2), Remote Control (Ctrl+3), News (Ctrl+7 with unread badge `#C42B1C`).
  * Footer Menu: Settings (Ctrl+5), Runtimes (Ctrl+4), About (Ctrl+6).
- **TitleBar Context:** Server name pill with live status dot and bullet separator (`Text="  •  "`) displayed on detail view navigation.
- **Host Health Pill:** Right-aligned activity badge displaying live host health status from `INativeMetricsProvider`.

---

## 3. Dashboard & Instance Cards Verification

- **Header:** Title "Instances" paired with "New Instance" primary action button.
- **Skeleton Loaders:** 4-card pulsing grid active during initial asynchronous registry load.
- **Empty State:** Centered card with `CornerRadius="16"`, circular package badge, "No instances found" header, subtitle, and "Create Instance" button.
- **Instance Cards:**
  * Header: Server Name, Pin icon, Minecraft version badge, Engine type badge, Cross-play badge, Simple Voice Chat badge, Description, and live Status indicator.
  * Context Menu: Pin/Unpin, Hide/Show, Open Console, Manage Players, Export Instance, Copy Crash Report, Open Folder, Delete Instance.
  * Metadata Grid: 3-column `UniformGrid` displaying `Last Played` (or `Uptime`), `Created`, and `Platform`.
  * Metrics Grid: 3-column `UniformGrid` displaying `CPU`, `RAM`, and `PLAYERS` count (player management is a separate action).
  * Connections Block: Dynamic display of Primary Tunnel IP, LAN IP, and Bedrock Numeric / Hostname tunnels with one-click copy buttons.
  * Action Buttons (Stopped): 2x2 grid containing `Start` (Primary), `Logs` (Secondary), `Files` (Secondary), `Settings` (Secondary).
  * Action Buttons (Running): 2x2 grid containing `Stop` / `Abort` (Danger), `Restart` (Secondary), `Console` (Primary), `Settings` (Secondary).

---

## 4. New Instance Wizard Verification

- **Top Header:** Back button, "Create a New Instance" title, "Import Modpack" (with BETA badge), and "Import Instance" button.
- **Left Column (Identity & Software):**
  * Server Name and Description input fields.
  * Server Type ComboBox supporting Vanilla, Paper, Fabric, Forge, NeoForge, official Bedrock (Linux x64 only), PocketMine (PHP), and Pumpkin.
  * Minecraft Version ComboBox with asynchronous provider lookup and "Show Snapshots" toggle.
  * Cross-play CheckBox ("Enable Cross-play (Geyser + Floodgate)").
- **Right Column (World & Gameplay Settings):**
  * World Seed, World Generation Type (Default, Flat, LargeBiomes, Amplified).
  * Default Gamemode (Survival, Creative, Adventure, Spectator), World Difficulty (Peaceful, Easy, Normal, Hard).
  * Players Limit and Custom World Upload (.zip / .mcworld) with native file picker browse.
- **Sticky Footer Action Bar:**
  * EULA acceptance checkbox with hyperlink to Mojang EULA.
  * Asynchronous download progress bar, stage indicator, and status text.
  * "Cancel" and "Create and Download" buttons.

---

## 5. Server Console Verification

- **Action Toolbar:** Back button, "Auto-scroll" toggle, "Copy Logs" button, search input, regex search toggle (`.*`), log level filter toggles (`Chat`, `Info`, `Warn`, `Error`, `Sys`), and "AI Summary" high-contrast button.
- **Terminal Area:** Monospace typography (Cascadia Code, JetBrains Mono, Consolas, Menlo), ANSI color formatting, active terminal status pill, log entry counter, and automated crash diagnostics alert banner.
- **Command Input:** Live command text box with command history navigation (Up/Down arrow keys) and primary "Send" button.

---

## 6. Historical baseline (not the current platform gate)

```
Test run for D:\Projects\PocketMC\pocket-mc-linux-mac\PocketMC.Tests\bin\Release\net8.0\PocketMC.Tests.dll (.NETCoreApp,Version=v8.0)
A total of 1 test files matched the specified pattern.

Passed!  - Failed:     0, Passed:   212, Skipped:     0, Total:   212, Duration: 34 s - PocketMC.Tests.dll (net8.0)
```

This archived result was produced on a Windows host. It does not verify native Linux/macOS packaging or the current branch. Run the current unit and desktop smoke suites on the commit being tested.

### Desktop wallpaper and unsupported sessions

**Blurred Wallpaper** prefers the image you explicitly pick. Without one, the port tries the desktop wallpaper: GNOME/Cinnamon/MATE background settings, the KDE Plasma image wallpaper plugin, Xfce desktop background properties, or macOS AppKit's [desktop image URL for the main screen](https://developer.apple.com/documentation/appkit/nsworkspace/desktopimageurl(for:)). GNOME's [documented background setting](https://help.gnome.org/system-admin-guide/desktop-background.html) is a local file URI. The app reads these settings; it never changes the system wallpaper or fetches a remote image.

An unavailable desktop API, a sandboxed/screenless session, a dynamic wallpaper/codec that cannot be decoded, or an unreadable file falls back to the bundled image. Choose a normal local image manually for a deterministic backdrop, or select **None** to disable it. Multi-display desktops with different images may use the main/first supported desktop rather than following the app window. The app rechecks while visible and when returning to it; edits to the same file invalidate the blur cache. Native wallpaper discovery still requires verification in real sessions. Unit fixtures do not prove AppKit, KDE, Xfce, GNOME or the compositor worked on a live desktop.
