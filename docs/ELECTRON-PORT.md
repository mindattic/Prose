# Prose Electron port: caller inventory

Ticket PRS-T1711, epic PRS-T1541. Standard: `mindattic-agent-standard/docs/ELECTRON-STANDARD.md` section 6.
Taken 2026-12-22. Paths are relative to the Prose repo unless they start with another repo or a drive.

Marks: **kept** (UiHost, Hub or kit keeps it), **repointed** (the caller changes; task proposed below),
**shimmed** (`MindAttic.Components.Electron.Shim`). **Nothing needs a shim**: no other repo's binary has
either exe name compiled in.

## Windows

| Window | XAML | Lines | Size | Min size |
|---|---|---|---|---|
| Launcher.exe MainWindow, title `Prose` | `src/Prose.Launcher/MainWindow.xaml:6` | 48 | 520 x 500, `NoResize`, centred | none set (fixed size) |
| Writer.exe MainWindow, title `Prose Writer` | `src/Prose.Writer/MainWindow.xaml:9` | 34 | 1500 x 1000, centred | none set |

The other XAML files are `src/Prose.Launcher/App.xaml` and `src/Prose.Writer/App.xaml` (12 lines each, theme merge only).

`createApp({ window })`: Launcher is `{ width: 520, height: 500, minWidth: 520, minHeight: 500 }`, not resizable.
Writer is `{ width: 1500, height: 1000 }`; WPF sets no minimum, so the port chooses one.

PRS-T1541's other two windows have no XAML. Codex replaces the Hub pages `/repo` and `/texts`
(`src/Prose.Hub/Program.cs:456-473`, components in `src/Prose.WriterUi`). Observer replaces `/app`
(`src/Prose.Hub/Components/App.razor:1`, tabs in `src/Prose.ObserverUi`). Both Hub routes are **kept**.

## Executable names

| Caller | Names | Mark |
|---|---|---|
| `R:\Apps\MindAttic Apps\Prose.lnk` | `R:\Apps\Prose\Launcher.exe` | repointed (release feature, to `Prose.Electron.exe`) |
| `Auto.GamePlay/tours/mindattic.tourgroup.json:927` | `Launcher.exe` (`kind: app`, `walk: false`) | repointed (task 1) |
| `.agent/run.json:2` | `Launcher.exe` | repointed |
| `.agent/publish.json:5-6` | Writer and Launcher projects | repointed (`kind: electron`, `beside`) |
| `run.ps1:135-136` (and its `run.bat` writer, `:274-294`) | `Writer.exe`, `Launcher.exe` | repointed |
| `src/tools/launch-app.ps1:50,53` | `Writer.exe`, `Launcher.exe` | repointed |
| `src/Prose.Launcher/MainWindow.xaml.cs:56` | starts `Writer.exe` beside itself | replaced by the in-app Writer window |
| `writer.bat:2,4`, `suite.bat:2,5` | `Prose.Writer.exe` (no build produces that name), `dotnet run --project src\Prose.Writer` | repointed or deleted with WPF |
| `.agent/commands/launch.md:10`, `redeploy.md:86-103`, `.prose/hooks/start-prose-hub.ps1:26` | prose and comments | repointed at retire |

No Scheduled Task and no MindAttic.Scheduler job starts Writer.exe or Launcher.exe (the two Prose tasks,
`MindAttic.Docs.Wiki.Sync` and `Prose.GLMZ.Wiki.Sync`, run PowerShell scripts under `tools/wiki`).
No desktop or Start menu shortcut names them.

## Switches, pipes, mutexes, protocol, app bus

- Command-line switches: **none**. Neither app reads `e.Args` or `Environment.GetCommandLineArgs`.
- Named pipes, mutexes (so no single-instance guard today), `x://` or other protocol registration, app-bus
  source names: **none** in Prose.Launcher, Prose.Writer, Prose.WriterUi or Prose.ObserverUi.

## What the apps themselves reach (the port must keep these)

| Contract | Where | Mark |
|---|---|---|
| Hub at `http://127.0.0.1:5900`, `/api/health` | `src/Prose.Writer/HubProcess.cs:17` (linked into Launcher, `Prose.Launcher.csproj:20`) | kept (Hub is the UiHost) |
| Starts `Hub.exe` beside itself; sets `ASPNETCORE_ENVIRONMENT=Development` if unset; never starts a second | `HubProcess.cs:25,153` | kept (Electron main) |
| Finds running `Hub` / `Prose.Hub` processes | `HubProcess.cs:66` | kept |
| Opens `/writer`; browser profile `%LOCALAPPDATA%\MindAttic\Prose.Writer\WebView2` | `src/Prose.Writer/MainWindow.xaml.cs:278,134` | `/writer` kept; check what `localStorage` settings must carry over |
| Microphone allowed for the Hub origin only | `MainWindow.xaml.cs` `OnPermissionRequested` | kept (Electron permission handler) |
| Zoom on, browser accelerator keys and context menu off; health watch and auto-reconnect | `MainWindow.xaml.cs` | kept |
| Crash log `%TEMP%\prose-writer-error.log` | `src/Prose.Writer/App.xaml.cs:9` | replaced by app logging |
| Starts `<Release folder>\KdpPublish\KdpPublish.exe` | `src/Prose.Launcher/MainWindow.xaml.cs:90` | kept |
| Opens `wt.exe -d D:\Projects\MindAttic\Prose claude`, else PowerShell | `Prose.Launcher/MainWindow.xaml.cs:103-127` | kept |
| Opens `/app` in the browser | `Prose.Launcher/MainWindow.xaml.cs:133` | replaced by the Observer window |

## x:Name ids (become DOM ids)

No tour, test or doc names one of these, and there is no `AutomationProperties.AutomationId`. The TourGroup
entry has no stops. Keep the strings as DOM ids anyway.

| Window | x:Name (line in MainWindow.xaml) |
|---|---|
| Launcher | `HubStatus` (17), `WriterButton` (20), `KdpButton` (27), `CliButton` (34), `HubButton` (41) |
| Writer | `Splash` (14), `SplashStatus` (17), `ConnectButton` (27), `Web` (32) |

Unit tests reach the Razor components by type (`src/Prose.UnitTests/LampSettingsTests.cs:736,757`) and the
stylesheet by path (`TokenContrastTests.cs:242`); they matter only if `Prose.WriterUi` is moved or deleted.

## Proposed caller tasks

1. Auto.GamePlay: change the `Prose` TourGroup entry to `kind: electron`, `exe: Prose.Electron.exe`
   (after the release feature; needs `--tour`).
2. MindAttic.Launcher (not an exe-name caller, noticed while searching):
   `MindAttic.Launcher/Services/ProjectCompanionService.cs:86` still names the old
   `C:\Apps\Prose\Prose.Hub\Prose.Hub.exe`; point it at the deployed `Hub.exe`.
