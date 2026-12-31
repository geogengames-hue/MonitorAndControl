# 🖥️ Monitor & Control
### Free Parental Control App for Windows

**Track. Limit. Protect.**  
Set daily screen time limits per app, enforce schedules,  
and monitor usage — all from a beautiful web dashboard.

## 💡 Why Monitor & Control?

| Problem | Our Solution |
|---------|-------------|
| 😤 Kids play games all night | ⏰ Auto-close apps when time limit is reached |
| 🎮 Hard to track which games they play | 📊 Real-time dashboard with usage charts |
| 😴 Gaming during school hours | 📅 Schedule rules (e.g. only 15:00–21:00) |
| 🏃 Kids close the app | 🛡️ Watchdog service auto-restarts it |
| 📧 Not home to check | 📨 Email alerts & remote commands via Gmail |
| 🌍 Language barrier | 🗣️ English, German, Spanish, French, Russian |

---

> 👨‍👩‍👧 **For parents** who want to manage their children's gaming time  
> without intrusive restrictions — runs silently in the background.

## Features

- **Shared limit groups** — combine apps such as games into one daily allowance; simultaneous group members consume the shared pool only once

- **Real‑time usage tracking** — counts foreground use by default, with optional per-app background tracking
- **Concurrent app accounting** — a foreground game and opted-in background communication apps can accumulate time simultaneously
- **Overlay focus filtering** — prevents voice and notification overlays from being mistaken for deliberate app switches
- **Lock and idle awareness** — tracking always pauses on the Windows lock screen, with optional configurable idle suspension
- **Tracking diagnostics** — shows which processes are counted, ignored, paused, or running without background permission
- **Scheduled parent summaries** — optional daily, weekly, or monthly email reports with automatic next-start catch-up
- **Tamper alerts** — optional email/webhook alerts for deleted data/config, clock changes, watchdog failure, and repeated login failures
- **Daily time limits** — set per‑app limits (e.g. Fortnite 120 min/day); apps are auto‑closed when exceeded
- **Graceful countdown** — full‑screen warning popup with countdown before an app is killed
- **Bonus time** — grant extra minutes from the dashboard without changing limits
- **Schedule rules** — define allowed hours per app (e.g. weekdays 15:00–21:00)
- **New programs need your OK** — optional: a program that was not on the PC when you turned it on stays closed until you allow it from the phone alert or PC Time
- **Ask to open a site** — when the child lands on a blocked website they can ask you; the alert has Allow and Not now buttons
- **Always-allowed apps** — school apps, a calculator or a music tutor are never closed by schedules, limits, homework mode or Block now, and time in them does not use up PC time
- **Break reminders** — after a stretch of use (for example 45 minutes) the PC locks for a short break
- **App categories** — a group such as "Games 1 h" can cover every game, including ones installed later
- **Auto‑detection** — scan the system for installed games/apps and add them with one click
- **Web dashboard** — responsive SPA with live status, usage charts, history, logs, and settings
- **Multi‑language** — English, German, Spanish, French, Russian (auto‑translates the dashboard UI)
- **Email control** — receive alerts and send commands via Gmail (optional)
- **Webhook alerts** — POST JSON to a custom endpoint on limit breach
- **Watchdog service** — optional Windows service that restarts the monitor if it crashes
- **Admin password** — protect dashboard changes and shutdown
- **Remote dashboard login** — remote users are redirected to a login page; authenticated sessions use an HTTP-only cookie and can be explicitly logged out
- **Secure defaults** — the dashboard binds to localhost by default, and remote API access is denied until an administrator authenticates
- **Config export/import** — backup and restore limits, schedules, groups, account limits, website rules, homework and always-allowed apps, categories, app mappings, and tracking policies
- **Hotkey** — `Ctrl+Alt+H` opens the dashboard by default and can be changed in Settings

---

## Screenshots

![Dashboard](screenshots/dashboard.png)
![Usage](screenshots/usage.png)
![History](screenshots/history.png)
![Limits](screenshots/limits.png)
![Schedule](screenshots/schedule.png)
![Log](screenshots/log.png)

---

## How It Works

Monitor & Control consists of three executables:

| Component | File | Description |
|-----------|------|-------------|
| **Monitor** | `DeviceMon.exe` | Main application — tracks usage, enforces limits, hosts the web dashboard |
| **Watchdog** | `GameHost.exe` | Windows service that restarts the monitor if it crashes. **Auto-installs when you run DeviceMon.exe** — it prompts for admin elevation once, then runs silently in the background |
| **PopupHost** | `PopupHost.exe` | Child process launched by the monitor to show full‑screen warning popups with countdown |

> **Note on executable names:** `DeviceMon.exe` is the Monitor & Control app and `GameHost.exe` is the watchdog. The names are intentionally generic to avoid drawing attention on a child's PC — keeping them as-is is recommended.  
> If you must rename them, you'll need to edit the corresponding constants in `Program.cs` (e.g., `AppName`, `WatchdogServiceName`, `WatchdogExeName`) and `Watchdog/Program.cs` (e.g., `ServiceName`, `MonitorExeName`, `WatchdogExeName`), then rebuild. There's no configuration file for this — the names are baked into the code.

### Watchdog — how auto-install works

When you run `DeviceMon.exe`, it automatically looks for `GameHost.exe` in the same folder. If the watchdog service is not installed (or needs updating), DeviceMon silently asks for administrator privileges via a UAC prompt and installs/updates it. After that:
- The watchdog runs as a Windows service named `GameHost`
- It checks every 5 seconds whether `DeviceMon.exe` is still running
- If the monitor process is missing, the watchdog relaunches it in the active user session
- No further UAC prompts — the service runs under the SYSTEM account
- If you ever want to remove it, see the [Watchdog uninstall](#installing-the-watchdog-optional-requires-admin) section

### Data storage

- **SQLite database** at `C:\ProgramData\SystemHelper\monitor.db` — usage records, limits, schedules, app tracking policies, settings
- **Log file** at `C:\ProgramData\SystemHelper\events.log`
- **Watchdog log** at `C:\ProgramData\SystemHelper\watchdog.log`
- **Configuration** at `appsettings.json` (alongside the exe)

> **Tamper protection:** The GameHost watchdog (running as SYSTEM) locks `monitor.db`
> and `events.log` so a standard (child) user can read/write them but **cannot delete
> or rename them** — closing DeviceMon no longer lets them wipe usage history. The
> watchdog also keeps SYSTEM-only backups under `C:\ProgramData\SystemHelper\Protected\`
> and restores the database (and `DeviceMon.exe`) if either goes missing. This
> protection is released automatically when GameHost is uninstalled.
>
> *(Older installs stored these files under `%LOCALAPPDATA%\SystemHelper\`; they are
> migrated to the protected location automatically on first launch of this version.)*

### Usage tracking modes

Tracking behavior is configured independently for every process using the **Background** and **Filter overlays** columns in the Limits table. Both options are off by default. The checkboxes save immediately and do not require the application to have a daily limit.

| Option | Behavior |
|--------|----------|
| **Foreground only** | Default mode. Time is counted while the application's window is the accepted foreground window. |
| **Count while running in background** | Counts time whenever the configured process is running, including while minimized or behind another application. |
| **Ignore voice/notification overlay focus** | Rejects short or unattended focus changes from non-main overlay windows. A genuine switch to the application's main window must be stable and associated with recent keyboard or mouse input. |

Background accounting is concurrent. For example, if a game is in the foreground while Discord, Telegram, Signal, Skype, Teams, Zoom, or another opted-in application is running, the same elapsed second can be added to both applications. An application is counted only once per sample even if it is both foreground and enabled for background tracking.

When several executables map to the same app name, they share one usage total and limit. Reaching that limit closes every running executable mapped to the app, not only the first process.

### Shared limit groups

The Limits page can combine tracked applications into a named group such as **Games** with one shared daily allowance. Time used by any member consumes the group pool. If multiple members run simultaneously, the group records real elapsed time only once instead of adding every member's duration. An app can belong to at most one group and may still have an individual limit; reaching either limit blocks that app. A group breach shows one countdown for the group, closes running members, and blocks every member for the rest of the day. Shared group totals appear separately in Today and History so they are not added to individual-app totals. Group definitions are included in configuration export/import, and importing definitions preserves existing group history and today's consumed allowance.

### App categories

A group can also cover a whole **category**: in the group form choose **+ all Games** (or Social apps, Video apps, Browsers, School apps). The group then counts every app of that category, including a game first installed after you made the group, so "Games 1 h" cannot be dodged with a new game. DeviceMon guesses each app's category from its name and from where it is installed (Steam, Epic, Riot, Xbox, GOG, Ubisoft, EA, Roblox, Battle.net and Minecraft folders count as games). **Limits > App categories** lists the apps seen and the guesses; change one from its dropdown if it is wrong, or choose **No category**. An app ticked by name in a group belongs only to that group, so one game can still have its own group. Only one group per account can cover a category. Category choices and group categories are part of **Protect limits** and of the configuration backup.

> **Important:** Background mode measures process runtime, not microphone activity. An application left open but unused continues accumulating time, and its daily limit can be reached while it remains in the background.

Usage is sampled approximately once per second using a monotonic clock. Large timing gaps caused by sleep, hibernation, or a stalled process are discarded instead of being charged as usage. Accumulated time is persisted according to `FlushIntervalSec`.

Tracking always pauses while the Windows desktop is locked. **Settings → Pause all usage tracking when idle** can optionally pause foreground and background accounting after 1–240 minutes without keyboard or mouse input; it is disabled by default because controllers, video playback, and voice calls may not generate normal Windows input.

The Live tab's **Tracking Diagnostics** card explains each running configured process: counted as foreground, counted in background, not counted because background mode is disabled, or paused because Windows is locked/the user is idle.

The dashboard uses a responsive premium control-console layout: a live activity hero, asymmetric diagnostics/usage cards, an action dock, icon navigation, grouped settings panels, compact data tables, and horizontal mobile navigation. Purpose-specific cyan, violet, amber, blue, green, and red accents distinguish content and actions. Staggered entrances, card depth, animated charts, button highlights/click ripples, and a gently animated live visual add polish while honoring the operating system's reduced-motion preference.

Settings action rows are responsive, including a custom backup-file picker that shows one truncated filename without duplicating the browser's native file status.

### Scheduled summaries and tamper alerts

Both features are disabled by default and configured under **Settings → Scheduled Reports & Security Alerts**. Summaries support daily, weekly, or monthly delivery using the computer's local time. Weekly reports have a weekday selector; monthly reports accept days 1–31 and automatically use the month's last valid day when necessary.

If the computer is off at the scheduled time, the app sends only the latest missed period after the next startup. The due period is marked complete only after email delivery succeeds. Summary email requires Gmail credentials but does not require breach-notification email to be enabled.

Tamper alerts use every configured channel available: email and webhook. Alerts are deduplicated while a condition remains active and cover missing database/config files, clock jumps of at least five minutes, an unavailable/stopped watchdog, watchdog recovery after DeviceMon was terminated, and dashboard login lockouts after repeated failures. Watchdog-restart delivery is attempted three times; its marker is retained after repeated failure so it can be retried after the next startup. Routine app-start emails are suppressed for two minutes after watchdog recovery so they do not obscure the tamper event.

Limit notification emails have separate switches for **limit reached** (the countdown begins) and **app closed** (enforcement completed). Webhooks already use distinct `limit_breach` and `app_killed` event types. Existing installations migrate the former combined email switch to both new switches until the parent saves new preferences.

Email commands are acknowledged separately by every DeviceMon installation instead of relying on Gmail's shared read/unread flag. Therefore a broadcast such as `mc: status` is processed once by every configured computer, while `mc: @device-id status` is processed only by its target. On the first run after upgrading, previously read commands are recorded without replaying them.

The **app closed by enforcement** email switch applies to limited apps that DeviceMon terminates. It does not report DeviceMon itself being terminated; enable **Tamper alerts** for watchdog recovery emails after DeviceMon is forcibly closed.

The **Today** and **History** tabs include a **Show foreground/background breakdown** checkbox. When enabled, charts use stacked foreground and background segments and tables show Foreground, Background, and Total columns. If an opted-in background app becomes the accepted foreground app, that interval is classified only as foreground and is never double-counted.

Usage recorded by an older release has only a total and cannot be reconstructed by source. After upgrading, that time is shown as **Legacy** / **unclassified** in breakdown mode while its original total remains unchanged. New usage is classified fully.

Existing databases are upgraded automatically. Tracking policies are also included in configuration exports and restored during import.

`DefaultLimits` and `Schedule` from `appsettings.json` are imported only when the SQLite database is created for the first time. After initialization, the database is authoritative: limits or schedules removed in the dashboard remain removed after restart. To force a fresh first-start import, delete `C:\ProgramData\SystemHelper\monitor.db` — but note the watchdog protects this file (see [Data storage](#data-storage)), so you must first uninstall GameHost (as admin) to release the lock.

---

## Section A — For Developers: Building from Source

### Prerequisites

- [.NET 8 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/8.0) (any platform that supports `net8.0-windows`)

### Build & publish

```powershell
# Publish all components (framework‑dependent, ~2 MB each)
.\publish.ps1

# Output goes to: bin\Release\net8.0-windows\win-x64\publish\
```

The script publishes four projects:
1. `MonitorAndControl.csproj` → `DeviceMon.exe`
2. `Watchdog\SystemHelperWatchdog.csproj` → `GameHost.exe`
3. `PopupHost\PopupHost.csproj` -> `PopupHost.exe`
4. `UpdateAgent\UpdateAgent.csproj` -> `UpdateAgent.exe`

It also copies `appsettings.json`, the `wwwroot/` folder, and PowerShell helper scripts.

Finally it zips that folder and embeds it in `Installer\Installer.csproj`, producing the single-file installer `bin\Release\net8.0-windows\win-x64\installer\MonitorAndControlSetup.exe` (kept outside the `publish` folder so it is not part of `DeviceMon.zip`). The installer extracts the embedded files to a temporary folder and runs the bundled `install.ps1`.

### Cutting a release

`release.ps1` does the whole release in one step and refuses to ship a bad package:

```powershell
.\release.ps1            # test, publish, and build verified packages in dist\<version>\ (uploads nothing)
.\release.ps1 -Upload    # also create the GitHub release (needs gh logged in, a clean tree, and everything pushed)
```

It checks that all projects (including the installer) share one version, runs the tests, verifies the published executables and `appsettings.json`, and creates `DeviceMon.zip` + `DeviceMon.zip.sha256` (the stable names the remote auto-update URL uses) plus a versioned copy. It then re-verifies that each zip matches its `.sha256` - a mismatched pair is rejected by the SYSTEM updater. With `-Upload` it asks for confirmation, publishes the release for the pushed commit, and downloads the files back to confirm the hashes match. `MonitorAndControlSetup.exe` is copied to `dist\<version>\` and uploaded with the release as the download for first-time installs.

### Code signing & Windows Defender SmartScreen

Windows Defender SmartScreen displays a warning ("Windows protected your PC") on new executables when they lack a verified digital signature or when a newly signed certificate has not yet accumulated sufficient download reputation across Microsoft's network.

The repository contains no signing key or certificate. Builds are signed only with a certificate you supply, and are **unsigned** otherwise (the scripts print a warning):
1. Set `CODE_SIGN_CERT_BASE64` (Base64 of your `.pfx`) and `CODE_SIGN_PASSWORD` as GitHub Secrets or environment variables, or `CODE_SIGN_CERT_PATH` for a `.pfx` on disk. `publish.ps1` then signs the four executables and `MonitorAndControlSetup.exe`.
2. For real releases run `.\release.ps1 -Upload -RequireSigning`: it stops if no certificate is configured or any executable is unsigned, instead of publishing unsigned files.
3. **SmartScreen reputation:** with a standard OV certificate, SmartScreen builds trust over time as users run the signed installer. Until then (and for unsigned builds) the warning can still appear.

See [`certs/README.md`](certs/README.md) for full instructions and conversion commands.

### Publish options

```powershell
# Self‑contained (includes .NET runtime, ~50 MB, no runtime needed on target)
dotnet publish .\MonitorAndControl.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true

# Framework‑dependent (requires .NET 8 Runtime on target)
dotnet publish .\MonitorAndControl.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true
```

### Project structure

```
MonitorAndControl/
├── Program.cs              # Entry point, DI, startup
├── appsettings.json        # Default configuration
├── Data/
│   └── UsageDatabase.cs    # SQLite data layer
├── Models/                 # Data models (AppConfig, AppLimitRule, ScheduleRule, etc.)
├── Services/
│   ├── Logger.cs           # File‑based logger
│   ├── Localization.cs     # .resx string localization
│   ├── WindowTracker.cs    # Foreground polling, app policies, overlay filtering
│   ├── UsageTracker.cs     # Concurrent foreground/background usage accumulation
│   ├── LimitEnforcer.cs    # Limit checking + kill logic
│   ├── SchedulerService.cs # Time‑based schedule enforcement
│   ├── NotificationService.cs  # Webhook notifications
│   ├── EmailService.cs     # Gmail SMTP/IMAP integration
│   ├── HotKeyService.cs    # Global dashboard hotkey
│   ├── PasswordHasher.cs   # PBKDF2 password hashing
│   ├── SecretProtector.cs  # DPAPI credential protection
│   └── DiscoveryService.cs # Scans for installed games/apps
├── UI/
│   └── HiddenForm.cs       # System tray icon + hotkey form
├── Web/
│   ├── DashboardServer.cs  # ASP.NET Minimal API (REST + SSE)
│   └── wwwroot/            # SPA dashboard (HTML, JS, CSS, i18n JSON)
├── Resources/              # .resx localization files
├── PopupHost/              # Warning popup child process
|-- UpdateAgent/            # Self-update helper launched from dashboard
├── Watchdog/               # Windows service watchdog
└── Tests/                  # Unit tests
```

### Running from source

```powershell
dotnet run --project .\MonitorAndControl.csproj
```

Opens the dashboard at `http://localhost:5000` and runs in the system tray.

---

## Section B — For End Users: Using Pre‑Built Releases

### Quick start

**Easiest: one file.** Download `MonitorAndControlSetup.exe` from the [Releases](https://github.com/geogengames-hue/MonitorAndControl/releases) page and run it. It asks for administrator rights once, installs DeviceMon into `C:\Program Files\DeviceMon`, and installs and starts the `GameHost` watchdog. It contains every component (`DeviceMon.exe`, `GameHost.exe`, `PopupHost.exe`, `UpdateAgent.exe`, the dashboard files and `appsettings.json`), so nothing else needs to be downloaded or placed next to it. Setup runs on a PC with no .NET installed: if the .NET 8 Desktop Runtime or ASP.NET Core 8 Runtime is missing, it downloads it from Microsoft (signature-checked) and installs it first, so that PC needs internet access once. Running it again over an existing install updates it, and the setup log reports the version it found. Your `appsettings.json` is always kept: if the new version adds options your file lacks, Setup lists them and asks whether to add them with their defaults (recommended), keep your file as it is, or replace it with the new default file (a dated `appsettings.json.bak-...` backup is always written first). A manual install in another folder is found through its `GameHost` service, and its `appsettings.json` is carried over; that old folder is left in place for you to delete. For unattended installs add `-Quiet` (never waits for an answer; new options are merged) and/or `-AppSettings Merge|Keep|Replace`; either one makes Setup unattended, and it then closes itself when done. Other arguments, such as `-Language de`, do not. Other options of [`install.ps1`](#recommended-install-protected-program-files-location-requires-admin) can be passed on the command line, for example `MonitorAndControlSetup.exe -InstallDir "D:\DeviceMon"`.

**Manual alternative:**

1. **Download** the latest release from the [Releases](https://github.com/geogengames-hue/MonitorAndControl/releases) page (`DeviceMon.exe`, `GameHost.exe`, `PopupHost.exe`, and `UpdateAgent.exe` must be kept together in the same folder)
2. **Extract** the zip to a folder (e.g. `C:\MonitorAndControl`)
3. **Run `DeviceMon.exe`** (no admin required for basic usage)
   - On first run, it will detect `GameHost.exe` and ask for **administrator elevation** via a UAC prompt to install the watchdog service. This is optional — click **Yes** to enable auto-restart on crash, or **No** to skip (the app will still run normally)
4. **Open the dashboard** — press `Ctrl+Alt+H` by default or open `http://localhost:5000` in a browser
5. **Configure apps** — navigate to **Limits**, optionally set daily limits, and use the inline Background and Filter overlays checkboxes for any tracked process
6. **Configure schedule** (optional) — navigate to **Schedule** tab, set allowed hours

For remote access from another PC on the same network, see `appsettings.json` configuration below.

### Configuration (`appsettings.json`)

Place this file alongside `DeviceMon.exe`. All settings are optional — defaults are used when a key is missing.

```json
{
  "DashboardPort": 5000,
  "EnableRemoteDashboard": true,
  "DashboardBindAddress": "0.0.0.0",
  "KillDelaySeconds": 30,
  "ShowWarningOnChildPc": true,
  "PollIntervalMs": 1000,
  "FlushIntervalSec": 30,
  "HotKeyModifiers": "Control+Alt",
  "HotKeyKey": "H",
  "KnownApps": {
    "FortniteClient-Win64-Shipping.exe": "Fortnite",
    "RobloxPlayerBeta.exe": "Roblox",
    "Minecraft.Windows.exe": "Minecraft",
    "chrome.exe": "Chrome"
  },
  "DefaultLimits": [
    { "AppName": "Fortnite", "DailyMaxMinutes": 120 },
    { "AppName": "Roblox", "DailyMaxMinutes": 90 }
  ],
  "Schedule": [
    { "DayOfWeek": "Weekday", "StartTime": "15:00", "EndTime": "21:00" },
    { "DayOfWeek": "Weekend", "StartTime": "09:00", "EndTime": "22:00" }
  ]
}
```

| Key | Default | Description |
|-----|---------|-------------|
| `DashboardPort` | `5000` | Port for the web dashboard |
| `EnableRemoteDashboard` | `false` | Allow access from other PCs on the network |
| `DashboardBindAddress` | `127.0.0.1` | Bind address. When remote access is enabled, blank/localhost values are treated as `0.0.0.0` for LAN access |
| `KillDelaySeconds` | `30` | Seconds between limit breach warning and closing the app |
| `ShowWarningOnChildPc` | `true` | Show full‑screen popup before killing an app |
| `PollIntervalMs` | `1000` | Foreground window check interval (ms) |
| `FlushIntervalSec` | `30` | How often sampled usage is written to the database and limits are evaluated |
| `HotKeyModifiers` | `Control+Alt` | Default modifier keys for the dashboard hotkey. Can also be changed in dashboard Settings. |
| `HotKeyKey` | `H` | Default key for the dashboard hotkey. Can also be changed in dashboard Settings. |
| `KnownApps` | `{}` | Map of process names → friendly app names |
| `DefaultLimits` | `[]` | Daily limits imported only when the database is first created |
| `Schedule` | `[]` | Allowed-hours rules imported only when the database is first created |

> **Security note:** When remote access is enabled, remote users cannot open the dashboard until an admin password has been created from a trusted local dashboard. After setup, remote users are redirected to the login page. Successful authentication creates an HTTP-only session cookie; use **Settings → Logout** to end that browser session. The built-in dashboard listener is HTTP only; do not expose it beyond a trusted LAN unless you put it behind a TLS reverse proxy, VPN/tunnel, or a trusted local certificate setup.

### Tooltips and help mode

Hover over almost any control in the dashboard for a short explanation. On touch screens, tap the **?** button to turn on help mode: tapping an item then shows what it does instead of activating it. Tap **?** again to leave help mode. Descriptions are translated with the rest of the dashboard.

### Repeated-close alert and summary email

When tamper alerts are on, you get a normal alert each time the GameHost watchdog has to restart DeviceMon, plus a second **repeated close** alert when it happens 3 times within 30 minutes (once per burst). The summary email (**Settings → Summary**: daily, weekly or monthly, with day and time) now also lists how many times DeviceMon was restarted and each PC Time account's latest usage.

### Website time (no browser extension)

DeviceMon can show how long each website was open in the browser being used. It reads the address bar of the foreground **Chrome, Edge, Brave, Opera, Vivaldi or Firefox** window through Windows UI Automation, so nothing is installed in the browser.

- **Only the site name is stored** (for example `youtube.com`), never the page, search text or title. Time counts only while the browser is in front and the user is active (same idle and lock rules as apps). Private/Incognito/InPrivate windows are read like any other, so a site's daily limit also counts time spent in them (`(private window)` is only used when the address bar cannot be read); anything else that cannot be read is `(unknown site)`.
- See it under **History > Top Websites** and in the summary email. Turn it off with **Settings > Track time on websites** (existing data stays until you clear history).
- **Limits of this approach:** it reports what the address bar shows, so it can miss a site while the user is typing in the address bar, and a browser update that changes its address-bar control can break it (Firefox is best effort). It cannot see sites in apps that embed a browser, or block sites; it only measures time. Local network names without a dot (for example `router`) show as `(unknown site)`.

### Website limits and blocking

On the **Limits** page, under **Website Limits**, block a site completely (enter **0** minutes) or give it a **daily allowance** (for example `youtube.com`, 30 minutes). Subdomains such as `m.youtube.com` are included. When a site is blocked, **Chrome, Edge, Brave and Firefox show their own "blocked by your administrator" page**, also in private windows. A site with an allowance is unblocked again at midnight.

- **How it works:** DeviceMon tells the GameHost service every 30 seconds which sites are blocked, and the service writes them into the browsers Windows policy (`URLBlocklist`, and `WebsiteFilter` for Firefox). Only an administrator can change those keys, so the child cannot remove a block. Entries that were already in a browsers policy are left alone, and only the ones DeviceMon added are removed. Needs the GameHost service.
- **Protect limits includes website rules:** once you seal the limits, sites you block outright (0 minutes) stay blocked from the sealed copy, even if DeviceMon is closed or its database edited.
- **Limits:** other browsers (Opera, Vivaldi, portable or unusual ones) are not covered, a child who is an administrator can undo policies, and time allowances depend on the website-time tracking being on. A browser may need a minute to pick up a change, and a page already open can keep working until it is reloaded.

### Safe browsing and allow-list mode

On the **Limits** page, under **Website Limits**, two switches change what every **Chrome, Edge, Brave and Firefox** window may open (same mechanism and limits as website blocking):

- **Safe browsing** forces **SafeSearch** in Google and Bing and **YouTube Restricted Mode (strict)** in Chrome, Edge and Brave. The child cannot turn them off. (Firefox has no such policy, so only blocking applies there.)
- **Allow-list mode** blocks every website except the ones you add as **Always allow** (or with a daily allowance and time left). The dashboard on this PC (`localhost`) and the browsers own pages stay reachable. **Use with care:** a site often needs a login page or other sites to work, so add those too and **test with a spare account first**. A site you block or whose allowance is used up is never allowed.
- Both are part of **Protect limits**, so once sealed they cannot be switched off without your approval.

### Activity timeline

**History > Activity timeline** shows, hour by hour for a chosen day, which apps were in the foreground (a coloured bar per app) and the top websites. Only foreground time counts, so overlapping or background apps do not stack up. It keeps the last 90 days and is cleared with **Clear History**.

### Phone notifications and other PCs

Under **Settings > Phone notifications** choose **ntfy** or **Telegram** to get alerts (tamper alerts, time requests, lockouts, limit events) as a phone notification, next to email and the webhook. **Nothing is installed on the childs PC**; only your phone needs an app.
- **ntfy:** install the free ntfy app, subscribe to a long random topic name (for example `family-pc-7f3k9x2q`), and enter the same topic here. No account. Anyone who knows the topic can read the alerts, so keep it secret.
- **Telegram:** message `@BotFather` to create a bot, copy its token, find your chat ID, and enter both. The token is stored protected on this PC and never shown again.
- Because the topic or token lives on the childs PC, treat it as low-risk: it can only send you messages.
- **"PC went quiet" alert (optional):** a switched-off or unplugged PC cannot send an alert itself, so this uses a free outside check. At [healthchecks.io](https://healthchecks.io) create a check (Period 10 minutes, Grace 10 minutes, or a cron schedule covering the hours the PC is used), connect it to ntfy, Telegram or email, and paste its ping address into **"PC went quiet" check-in address**. The GameHost service calls that address every 5 minutes, also while nobody is signed in. When the calls stop (PC off, offline, service stopped) healthchecks.io alerts you, and again when the PC is back. The page shows the last successful check-in. Only https addresses on the internet are accepted. Note that it also alerts when the PC is simply switched off, so use a schedule if the PC is off at night.
- **Other PCs** (same page) adds shortcuts to other PCs dashboards in the sidebar. Each opens that PCs own dashboard in a new tab and you sign in there separately. Passwords are deliberately not stored: this PC belongs to the child, so it must not hold the keys to another one.

### Homework mode

One tap for focused time. Under **PC Time > Homework mode** press **Start 60 min** or **Start 120 min** (10 to 240 minutes in total). While it is on:

- the apps you listed under **Limits > Homework mode** are **closed** (and closed again if the child reopens them), and
- **only the websites you allow** (marked **Always allow**, or with time left on a daily allowance) can be opened in Chrome, Edge, Brave and Firefox, the same way as allow-list mode, so add the school sites first. If none are allowed, every website is blocked, and the page warns you.

The child sees a message when it starts. It ends by itself, and **ending it early needs your approval** (Windows prompt on the PC, remote PIN from another device), because that grants freedom. Starting needs none. The end time is kept by the SYSTEM service, so closing DeviceMon or editing its database does not cancel it. The list of homework apps is part of **Protect limits**. **Limits of this:** the end time uses the PC clock, so it relies on Windows letting only administrators change the system time (the default); and apps are closed on DeviceMon's next check (a few seconds), not instantly.

### New programs need your OK

Under **PC Time > New programs** press **Ask me before new programs**. The programs already on the PC (installed, or seen in each account) are recorded as allowed and keep working. A program installed, downloaded or copied later is **closed when it opens**, the child is told that you have been asked, and you get an alert with **Allow** and **Keep blocked**:

- **Allow** opens PC Time and asks for your approval (Windows prompt on the PC, remote PIN from another device), because it grants something. The child is told and can open it again.
- **Keep blocked** answers at once with a single-use link (it cannot allow anything). The child is told.
- The list in PC Time shows what is waiting, what you blocked and what you allowed; you can change your answer there. **Turn off** needs your approval.

The list is kept by the SYSTEM service, so the child cannot approve a program by editing DeviceMon's files. Your own administrator accounts are never held up, and neither is Windows itself or DeviceMon. Windows' own apps (Notepad, Calculator, Photos and the like) are never held up either. **Limits of this:** a program is recognised by the original file name built into it, so renaming a game to `chrome.exe` does not get it past, but a program without that information can still be renamed to an allowed name; it is checked when a program comes to the front, so a program without a window is not closed; and programs that were already on the PC when you turned it on count as allowed (including games that were installed but not yet tracked; a program file created after you turned it on never counts as already there). A program that was already there but whose built-in name differs from its file name may be asked about once. Turn it on first, then check the list after a day.

### Ask to open a blocked site

When the child is on a website that is blocked (blocked outright, its daily allowance used up, allow-list mode or homework mode), DeviceMon asks: **"youtube.com is blocked on this PC. Ask your parent to allow it?"** If they answer Yes you get an alert with **Allow** and **Not now**, and the request appears on the **Limits** page above the website rules.

- **Allow** opens Limits with the website form filled in (the site, the child's account, **Always allow**). Check it, or give it a daily limit instead, and press **Save**. Saving a rule that lets the site open answers the request. If limits are protected, open editing first as usual.
- **Not now** declines it (from the alert without signing in, or on the Limits page).
- The child is told the answer within about 30 seconds. They are asked again for the same site at most every 30 minutes, and one request per site waits at a time; requests lapse after a day.

It uses the same address reading as website time, also when website time is off (the address is then only checked, not recorded), and it is never offered in your administrator accounts. If another rule still blocks the site after you save (a block for everyone, a used-up allowance), the page says so and the request stays open.

### Always-allowed apps

Under **Limits > Always allowed**, list apps that DeviceMon must **never close**: not by the schedule (including "all apps" rules), app limits, shared groups, homework mode, **Block now** or the new-program check. Use it for school apps, a calculator or a music tutor. The list is part of **Protect limits**. Bedtime, PC time running out and **Lock now** are enforced by the SYSTEM service for the whole account (signing it out or locking it), so they still apply. Apps are recognised by their name in your tracked apps.

Time while an always-allowed app is **in front** does not use up the account's **PC Time** allowance. DeviceMon tells the SYSTEM service every few seconds; if DeviceMon is closed, the reports stop and the time is counted again. Only the real program counts: a program renamed to an always-allowed name is recognised by the name built into it (a program without a built-in name could still be renamed). Break reminders still count this time.

### Alerts that link to the dashboard, and new-program alerts

- **Phone alerts open the right page.** ntfy alerts have an **Open dashboard** button and a tap-to-open link; Telegram alerts end with the link. A time request opens PC Time, a new program opens Limits, tampering opens Logs. The link uses `http://<this PC>:<port>` when the remote dashboard is on; set **Dashboard address for links** (Settings > Phone notifications) to the address your phone really uses, for example `http://192.168.1.20:5000`. Your phone must be able to reach the dashboard, on the home network or over a VPN.
- **Answer a request from the notification:** a "more time" alert has three buttons. **Add 15 min** / **Add 30 min** open PC Time with the request filled in and ask for the remote PIN, so adding time is still approved like any other change. **Not now** declines at once: in ntfy it is one tap, in Telegram it opens a small page with a **Not now** button. Not now works without signing in because the alert carries a single-use link that can only decline that one request (it grants nothing); it expires with the request after 12 hours. Your phone must reach the dashboard for both (home network or VPN). Telegram may refuse buttons for a bare PC name; then the alert arrives without them, with the link as before.
- **New programs:** every few hours DeviceMon scans for installed programs and games and tells you about new ones (by email and phone) so you hear about them before they are used. The first scan only records what is installed. Turn it off with **Alert me when a new program is installed**.

### Limits for one account

The app limits on the **Limits** page add up everyone's time on the PC (a shared total). Under **Limits for one account** you can set a limit that counts **one Windows account's own time**, so two children sharing a PC can each have their own allowance (for example Minecraft 30 minutes for Anna and 90 for Ben).

**Groups, schedule rules and website rules** can also be made for one account: choose the account in the **Everyone** box of their forms (shared groups, the Schedule page, website limits). An account's group counts only that account's time; an app can be in one group for Anna and another for Ben, but not in two groups that apply to the same account. An account's website allowance counts only that account's browsing. Browser rules are set for the whole PC, so an account's website rules are put in place while **that account is the one at the screen** and taken out when someone else signs in or switches user (within about 5 seconds).

- Each signed-in account runs its own DeviceMon, which records that account's time and closes the app **in its own session only**. A limit for one account never affects another account.
- An account limit applies **on top of** a shared limit for the same app; the stricter one wins. Bonus time for an app applies to both.
- Account rules (app limits, groups, schedule, websites) are part of **Protect limits**. Homework mode, safe browsing and allow-list mode still apply to everyone, and account limits and account website rules are not yet part of the config export.
- Needs the GameHost service to list the Windows accounts. Time recorded before this feature counts only toward shared limits.

### Showing the child how much time is left

Turn on **Settings > Show the child how much time is left (taskbar icon)** and the child's own session shows a small icon in the Windows taskbar. **Hover** for a one-line summary (PC time left, bedtime, homework mode, the app with the least time) and **click** for the details of every limit that applies to that account. It is **off by default**, because it makes DeviceMon visible; everything else stays quiet. It refreshes every 30 seconds, and it is only informational: the child cannot change anything with it.

### Weekly trend report

The **History** page has a **This week vs last week** panel: bars per day for the last 7 days against the same days a week earlier, plus the top apps with their change. The summary email ends with the same comparison.

### Protecting the app limits

Two layers keep the child from lifting limits by editing `monitor.db`:

- **Always on (guard):** while DeviceMon runs it checks every 10 seconds whether the app limits or allowed-hours schedule were changed by another program. If so, the previous values are restored, logged, and you get a tamper alert if those are on. Changes made through the dashboard are never flagged. This cannot help if the child closes DeviceMon first.
- **Protect limits (sealed copy):** under **PC Time > Protect limits**, press **Protect limits** and approve it (Windows prompt on the PC, remote PIN from another device). The SYSTEM service then keeps a copy of your app limits, schedule and shared groups that the child cannot change. From then on DeviceMon puts them back if the database ever differs from the copy, **even after being closed and restarted**, and alerts you (even when general tamper alerts are off).
  - To change limits on purpose: press **Edit limits (10 min)**, approve it, make your changes on the Limits, Schedule and groups pages, then press **Finish editing** (or wait; DeviceMon seals the new limits when the window ends). If nobody finishes, the old copy is restored.
  - While protected, the Limits and Schedule pages show a notice. Importing a config also needs an editing window. **Remove protection** turns it off (needs approval).
  - Limits of this: the copy covers app limits, schedule, groups, website rules, homework apps and always-allowed apps (PC Time rules and the new-program list are already service-protected). A child who is already an administrator can still remove it.

### PC Time (per-account screen time)

Besides per-app limits, you can give a standard Windows account a **daily PC-time allowance** that applies across all apps (for example 180 minutes a day for one child, without touching other accounts).

- Time counts only while that account's session is **active and unlocked**; a locked screen, sleep and time on other accounts don't count. The allowance renews at midnight.
- When it runs out, the **GameHost service signs that account out**, and signs it out again on every new login until the next day. This closes the account's programs, so save work first. Warnings are shown at 10, 5 and 1 minutes remaining.
- Only enabled **non-administrator** accounts can be controlled. Accounts are tracked by Windows SID, so renaming one doesn't lose its rule. You can add a **bonus** for today only.
- Enforcement and counters live in the SYSTEM service, with files in `C:\ProgramData\DeviceMonScreenTime` that standard users can read but not change.
- **On the child PC, changing a rule needs Windows administrator approval** (a UAC prompt). Open the dashboard on that PC (`localhost`), go to **PC Time**, and confirm the prompt.
- **From another device, a remote PIN approves the change** instead, because no UAC prompt can be answered remotely. It is off until you set it: on the child PC, in an **Administrator** prompt, run `GameHost.exe --set-remote-pin` (and `GameHost.exe --clear-remote-pin` to turn it off). The PIN is typed there when you set it (not in the dashboard), and is stored only as a salted hash in a folder the child account cannot read; the service refuses remote changes if that folder is ever found to be readable or writable by the child. The dashboard asks for your admin password first, but it is the **PIN** that the service itself checks, so treat the PIN as the real key.
  - Five wrong PIN attempts lock remote changes for 15 minutes, doubling each time up to 24 hours (changes on the child PC keep working). A program running as the child can also try PINs directly against the service, bypassing the dashboard; the lockout limits that to a handful of guesses per day, and each lockout sends you an email or webhook alert even if general tamper alerts are off. Remote changes follow the tamper-alert switch.
  - **Trade-off:** the PIN travels through the dashboard process that runs under the child account, so a remote change is weaker than a UAC-approved one. Use a PIN that is long and different from your admin password. If you only ever make changes at the PC, leave the PIN unset.
- **When nobody is signed in on the PC**, the `GameHost` service serves a reduced dashboard on the same address, so you can still see Live and PC Time and change PC Time with the remote PIN. Everything else says it is available when a user is signed in. As soon as DeviceMon starts for a signed-in user it takes over and serves the full dashboard. The service never approves a change on its own: a change always needs the UAC prompt on the PC or the remote PIN.
- **Time zone:** any Windows account may change the time zone, which would move bedtime and start a new day early. The service **pins the time zone** it first sees, and bedtime, schedules, daily limits and the "today" of all counters keep using it. When Windows reports a different zone you get an alert, and **PC Time** shows **Use the new time zone**; accepting it needs your approval (Windows prompt on the PC, remote PIN from another device). Daylight-saving changes are handled automatically.
- **Weekend limit:** each account can have different minutes for Saturday and Sunday. Leave **Weekend minutes** at 0 to use the daily minutes every day.
- **Bedtime:** set a **Bedtime** and **Wake-up time** and the account is signed out from bedtime until wake-up, whatever allowance is left (and again if it signs in during that time). Warnings appear 10, 5 and 1 minutes before. Optionally set a later **Weekend bedtime**, used on Friday and Saturday nights.
- **Ask for more time:** at the 5-minute warning the child sees a Yes/No box, "Ask your parent for more time?". Answering Yes sends you an email/webhook alert (even if tamper alerts are off; turn it off with the database setting `TimeRequestAlertsEnabled=false`). Open **PC Time**, press **Add 15 / 30 / 60 min** next to the request, and save as usual (UAC on the PC, PIN from another device); saving closes the request. Phone alerts have **Add** and **Not now** buttons (see "Alerts that link to the dashboard"). Only one request per account can wait at a time, and it expires after 12 hours. Requests extend the daily allowance, not bedtime.
- **Break reminders:** set **Break after** (15 to 240 minutes of use in a row) and **Break length** (5 to 120 minutes), for example 45 and 10. When the time is up the account is sent to the Windows sign-in screen until the break is over (its programs keep running), with warnings 5 minutes and 1 minute before. Being away from the PC (locked, signed out, asleep) for a whole break length also counts as a break. **PC Time** shows "On a break until ...". Breaks are part of the PC Time rule, so changing them needs the same approval; 0 turns them off.
- **Lock now (pause this PC):** on **PC Time**, enter minutes and press **Lock now** to send the selected account back to the Windows sign-in screen immediately, for homework or dinner. Its programs keep running, and signing in again gets it locked again within a few seconds until the time is up; time spent locked is not counted against the allowance. **Unlock now** ends it early. Locking uses the same approval as other changes (UAC on the PC, the remote PIN from another device), lasts at most 12 hours, and works even for an account without a daily limit.
- Requires the GameHost service to be installed and running.

### Recommended install: protected Program Files location (requires admin)

For a child's PC, install DeviceMon into `C:\Program Files\DeviceMon` so the child **cannot delete or modify the application files**. Program Files grants standard users read-and-execute only, so the child can still be forced to close DeviceMon (Windows always allows ending your own process), but they cannot delete `DeviceMon.exe`, `GameHost.exe`, the DLLs, or `appsettings.json` — and the watchdog relaunches DeviceMon within ~5 seconds.

```powershell
# Run PowerShell as Administrator from the publish folder, then:
.\install.ps1

# Or specify source/target explicitly:
.\install.ps1 -SourceDir "C:\path\to\publish" -InstallDir "C:\Program Files\DeviceMon"
```

This copies the app to the protected folder and installs the `GameHost` watchdog pointing at it. The usage database and logs stay in `C:\ProgramData\SystemHelper` (writable so usage can be recorded, but protected against deletion — see [Data storage](#data-storage)).

#### Updating a Program Files install

Because the app folder is read-only to standard users, the in-dashboard updater can't write to it directly. You have two options:

1. **Re-run `install.ps1`** as Administrator against the new publish folder — it stops the watchdog, replaces the files, and restarts everything.

2. **Quiet remote updates** (no admin prompt, no physical access) — configure a trusted update source at install time. The `GameHost` service (SYSTEM) performs updates, so it can write to Program Files; the child-facing dashboard can only *trigger* a check, never choose the source.

   **Recommended — a stable "latest" URL so you can push *new* versions remotely:**
   ```powershell
   .\install.ps1 `
     -UpdateSource "https://github.com/<you>/<repo>/releases/latest/download/DeviceMon.zip" `
     -AutoCheckHours 24
   ```
   Upload two assets to each GitHub release with **stable names**: `DeviceMon.zip` and `DeviceMon.zip.sha256`. GameHost fetches the `.sha256` (default `<source>.sha256`, or set `-UpdateSha256Url`), and installs **only when the hash differs** from what's running — on the dashboard **Update** button and/or every `AutoCheckHours` (omit or `0` for button-only).

   **Alternative — pin one fixed version:**
   ```powershell
   .\install.ps1 -UpdateSource "https://…/MonitorAndControl-v1.05.zip" -UpdateSha256 "<hash>"
   # …or a folder / network share (button-only, no version check):
   .\install.ps1 -UpdateSource "\\server\share\DeviceMon" -UpdateUsername "user" -UpdatePassword "pw"
   ```

   The config is stored in a SYSTEM-only file (`C:\ProgramData\SystemHelper\Protected\update-source.json`) the child cannot read or change. After an update, GameHost relaunches DeviceMon in the child's session.

   **Your release workflow becomes:** build → upload `DeviceMon.zip` + `.sha256` to the release → (optionally) click **Update** from your own PC → it installs silently within seconds, or on its own within `AutoCheckHours`.

### Installing only the Watchdog (optional, requires admin)

**If you are not using `install.ps1`,** you normally don't need to do this manually either — when you run `DeviceMon.exe`, it auto-detects `GameHost.exe` in the same folder and offers to install the watchdog service with a single UAC prompt.

Manual watchdog install is only needed if you want to install it separately (e.g., deploying to a different folder after the fact):

```powershell
# Run PowerShell as Administrator, then:
.\install-watchdog.ps1

# Or specify a custom publish folder:
.\install-watchdog.ps1 -PublishDir "C:\MonitorAndControl"
```

To remove the watchdog:

```powershell
.\GameHost.exe --uninstall
# or
.\uninstall-watchdog.ps1
```

Once installed, the `GameHost` service runs under the SYSTEM account and automatically restarts `DeviceMon.exe` if it crashes — no further UAC prompts needed.

### Using the dashboard

**Navigation:**

| Tab | Description |
|-----|-------------|
| **Live** | Currently active app, tracking diagnostics, quick actions (pause, resume, block all, extend time) |
| **Today** | Bar chart and table of today's total usage, with optional foreground/background breakdown |
| **History** | Historical totals and foreground/background breakdown with filters, charts, and stats (7/14/30/90 days or custom range) |
| **Limits** | One combined table with per-process background/overlay checkboxes, optional daily limits, bonus time, status, and app management |
| **Discover** | Scan system for installed games/apps, add them with default limit |
| **Schedule** | Time‑based allowed hours rules per app |
| **Logs** | Real‑time event log with filtering |
| **Settings** | Kill delay, optional idle suspension, language, dashboard hotkey, auto-start, webhook, email, app update, admin password, backup/restore, health |

**Admin password:** On first setup, create it from the trusted local dashboard on the child PC. Remote browsers are then redirected to `login.html` and must authenticate before dashboard assets are served. The authenticated session is stored in an HTTP-only, SameSite cookie. Use **Settings → Logout** to clear it. The password also protects dashboard changes (pause, resume, reset, kill, settings edits) and shutdown.

**App update:** Put a freshly published package in a local folder or UNC share, or provide an HTTPS ZIP URL with its exact SHA-256, then use **Settings -> App Update**. HTTP URLs are rejected. For Windows 11 SMB shares, enter the optional SMB username/password. The updater runs silently without a UAC prompt, verifies remote ZIP contents before extraction, closes DeviceMon, copies the package, restarts DeviceMon, and attempts watchdog repair when permissions allow. After restart, Settings shows the last update result, timestamps, and recent `update.log` lines. Check `update.log` in the install folder for the full details if an update fails.

**Reset Today:** Resetting today's usage is synchronized with the tracking flush and clears both persisted and pending app/group counters, so pre-reset seconds cannot reappear later.

**Remote access:** Settings show the computer name and IP addresses. From another PC, open `http://CHILD_PC_NAME:5000` or `http://192.168.x.x:5000`.

**LAN HTTPS:** HTTPS always requires a certificate. For a local LAN, use one of these approaches:

- Put DeviceMon behind a reverse proxy with a certificate trusted by the parent devices.
- Use a real domain name that resolves to the LAN IP and issue a certificate with DNS validation.
- Use a private CA/self-signed certificate and install that CA/certificate as trusted on every parent device.
- Use a VPN/tunnel product that provides HTTPS at its edge.

Without one of those trust models, browsers will show certificate warnings because they cannot verify the local server identity.

### Email control (optional)

1. Enable 2‑Factor Authentication on your Gmail account
2. Generate an [App Password](https://support.google.com/accounts/answer/185833)
3. Configure in **Settings** → **Email Notifications & Control**
4. Reply to any alert email with one of these commands (prefix with `mc:` or `monitor:`):

| Command | Example | Description |
|---------|---------|-------------|
| `help` | `mc: help` | Shows all available commands |
| `status` | `mc: status` | Current app/process, limits, schedule, and the top eight apps used today |
| `@device command` | `mc: @bedroom status` | Run a command only on the PC with that Device ID |
| `set [app] [min] min` | `mc: set Fortnite 60 min` | Set daily limit for an app |
| `bonus [app] [min] min` | `mc: bonus Fortnite 15 min` | Add bonus time today |
| `extend [app] until bedtime` | `mc: extend Fortnite until bedtime` | Extend until end of allowed window |
| `set schedule [day] [start]-[end]` | `mc: set schedule weekday 22:00-06:00` | Add a schedule rule |
| `set kill-delay [sec]` | `mc: set kill-delay 60` | Change the kill delay |
| `add [process.exe] [name]` | `mc: add aces.exe Aces` | Register a new app to track |

Examples:
```
mc: status
mc: set Fortnite 120 min
mc: bonus Roblox 30 min
mc: extend Minecraft until bedtime
mc: set schedule weekend 09:00-22:00
mc: set kill-delay 30
mc: add chrome.exe Chrome
```

### Uninstallation

1. Remove the watchdog (if installed): run `GameHost.exe --uninstall` as Administrator
2. Delete the application folder
3. (Optional) Delete data: `%LOCALAPPDATA%\SystemHelper\`

---

## Translations

Supports English, German, Spanish, French, and Russian.

- **Dashboard UI:** Translated via JSON files in `Web/wwwroot/i18n/`
- **Warning popups:** Translated via `.resx` files in `Resources/`
- The language can be changed in **Settings** → **Language** (reloads the page)

To add a new language:
1. Copy `Web/wwwroot/i18n/en.json` → `Web/wwwroot/i18n/{code}.json` and translate the values
2. Copy `Resources/Strings.resx` → `Resources/Strings.{code}.resx` and translate the values
3. Add the option to the language `<select>` in `Web/wwwroot/index.html`

---

## FAQ / Troubleshooting

**Q: Something isn't working - how do I find out why?**
A: Open the dashboard, go to **Settings → Health** and click **Refresh Health**. Each check is marked ok / warning / problem: service status, which user DeviceMon runs as, whether the install folder is protected, where settings were loaded from, whether the dashboard hotkey is registered (and why not), update channel and last update result, and PC Time service status. **Copy report** puts the whole list on the clipboard so you can paste it when asking for help. The report never includes passwords or the hotkey combination.

**Q: The dashboard shows "?" instead of accented characters.**
A: Your JSON translation files may have been saved with the wrong encoding. Ensure all files in `Web/wwwroot/i18n/` are saved as **UTF-8**.

**Q: The watchdog service won't install.**
A: Run PowerShell **as Administrator**. The service requires elevation to create a Windows service.

**Q: I can't access the dashboard from another PC.**
A: Set `EnableRemoteDashboard` to `true` in the `appsettings.json` beside `DeviceMon.exe`, then restart DeviceMon. The app binds to all LAN interfaces when remote mode is enabled. Ensure the Windows Firewall allows port 5000.

**Q: How do I reset all usage data?**
A: The database is tamper-protected while GameHost is installed (a standard user, and even an admin, cannot delete it). To wipe it, uninstall the GameHost watchdog as administrator (this releases the lock), then delete `C:\ProgramData\SystemHelper\monitor.db` while DeviceMon is not running. It is recreated on next launch.

**Q: Where are logs stored?**
A: `C:\ProgramData\SystemHelper\events.log` for the main app, and `C:\ProgramData\SystemHelper\watchdog.log` for the watchdog service.

**Q: Can I run it without the web dashboard?**
A: No. The web dashboard is the primary UI.

**Q: DeviceMon.exe crashes on startup or won't launch.**
A: Make sure the .NET 8 Runtime is installed (see [Releases](https://github.com/geogengames-hue/MonitorAndControl/releases) for the link). Check `%LOCALAPPDATA%\SystemHelper\monitor.log` for errors. Try deleting the database file if it's corrupt.

**Q: The app runs but the dashboard won't load in my browser.**
A: Confirm nothing else is using port 5000. Run `netstat -aon | findstr :5000` in a terminal. If another process owns it, change the `DashboardPort` in `appsettings.json` and restart DeviceMon.exe.

**Q: Port 5000 is already in use. How do I change it?**
A: Add `"DashboardPort": 5001` (or any free port) to `appsettings.json` and restart DeviceMon. Then open `http://localhost:5001`.

**Q: How do I update to a newer version?**
A: Download the latest release ZIP, extract it to a folder. Go to **Settings → App Update** on the dashboard, point to the folder/UNC path or HTTPS ZIP URL with its exact SHA-256, and click Update. The app will close itself, copy the new files, and restart. See [App update](#using-the-dashboard) for details.

**Q: Some games/apps show as "Unknown App" even though they're running.**
A: The app only recognizes processes it has seen before. Add the unknown process from the **Discover** tab (auto-detect) or manually via **Limits → Add App**. You can also pre-map them in `appsettings.json` under `KnownApps`.

**Q: Why does the log alternate between my game and Discord/Telegram while the game stays visible?**
A: A voice or notification overlay can temporarily be reported by Windows as the foreground window. In the **Limits** table, enable **Filter overlays** for that process. The tracker will ignore non-main overlay windows and require a stable, recently user-initiated switch before changing the foreground app.

**Q: How do I count Discord, Telegram, Signal, Skype, Teams, Zoom, or another app while a game is active?**
A: Add the application through **Discover** or the Limits form, then enable **Background** for its process directly in the Limits table. This setting is generic and does not require a daily limit. The foreground game and background application will accumulate time concurrently.

**Q: Does background tracking detect when the microphone or a voice call is active?**
A: No. It counts whenever the configured process is running. This avoids application-specific microphone integrations, but it also means minimized or idle applications continue accumulating time until their process exits. Leave background tracking disabled when process runtime is not the behavior you want.

**Q: Can background tracking cause an application to reach its daily limit while minimized?**
A: Yes. Background-counted time uses the same daily usage total and limit enforcement as foreground time. Close the application when it is not being used, increase its limit, or disable background tracking.

**Q: Why is a running app not accumulating time?**
A: Open **Live → Tracking Diagnostics**. It shows whether the process is foreground, allowed in background, paused by the lock screen/idle setting, or simply running without background tracking enabled.

**Q: Does tracking continue while Windows is locked or the PC is idle?**
A: It always pauses while Windows is locked. Idle pausing is optional and disabled by default; enable it and choose a threshold in **Settings** if desired. Be cautious on PCs used with controllers, videos, or voice calls because those activities may not reset the Windows keyboard/mouse idle timer.

**Q: How do I set up email notifications?**
A: Enable 2FA on your Gmail account, generate an [App Password](https://support.google.com/accounts/answer/185833), and enter your Gmail address and the app password in **Settings → Email Notifications & Control**. See the [Email control](#email-control-optional) section for all commands.

**Q: Can I monitor multiple children on different PCs?**
A: Yes. Install the app on each child's PC and give each a unique **Device ID** in **Settings**. Emails include the device name, and you can target a specific PC with `mc: @bedroom status`. Each PC needs its own Gmail address or you can forward to a single inbox.

**Q: Does it work with Windows Store / UWP apps (e.g. Minecraft from the Store)?**
A: Yes. UWP apps appear as the background process that owns the window. The Discover tab should detect them. If not, manually add the executable name (e.g. `Minecraft.Windows.exe`) via **Limits → Add App**.

**Q: My child renamed DeviceMon.exe to bypass limits.**
A: The **watchdog service** (`GameHost.exe`) runs under SYSTEM account and tracks the monitor regardless of its filename. You can also set an **admin password** in Settings to prevent dashboard tampering. Physical access to the PC is ultimately controlled by the Windows user account permissions.

**Q: Can I pause monitoring temporarily without stopping the app?**
A: Yes. Click the **Pause** button on the dashboard **Live** tab or from the system tray icon context menu. Click **Resume** to continue tracking.

**Q: What happens when I close DeviceMon.exe?**
A: If the watchdog is installed, it restarts DeviceMon.exe within ~5 seconds. To fully stop, uninstall the watchdog first (`GameHost.exe --uninstall` as Admin), then close DeviceMon.

**Q: Does the app work offline / without internet?**
A: Yes. The dashboard and all monitoring features work entirely locally. Only email notifications/control require internet access.

---

## License

Fair Use License — see the [LICENSE](LICENSE) file for details.

- ✅ Free for personal, educational, and non‑commercial use
- ✅ Modify and distribute with attribution
- ❌ No selling, commercial redistribution, or republishing on app stores/public repositories
