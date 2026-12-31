# CLAUDE.md

Guidance for working in this repository. Keep it in sync with the code: update it whenever architecture, interfaces or conventions change.

## What ThixDock is

A **Docker manager for Windows, macOS and Linux** – an alternative to Docker Desktop (desktop app with a window and a tray / menu bar icon): the
**containers** (grouped by compose stack, with CPU and memory; start, stop, restart, pause, kill, delete – also with their anonymous volumes –, logs
live with ANSI colours, stats of the last minute, a **terminal** in the container, its **files** – browse, download, upload, read, delete, docker diff
marks –, inspect), **images** (pull with progress, tag, push, delete, search Docker Hub, build from a folder with build arguments, target stage,
platform and labels), **volumes** (with their data: browse, export .tar.gz, import, clone, empty), **networks**, **stacks** (compose projects: kept
in ThixDock, deployed with `docker compose` where the engine lives, their merged logs), **templates** (saved "run a container" forms),
**engines** and **registries**. Its own engine, the **ThixDock engine**: Windows = a WSL 2 distribution "ThixDock" from Alpine's mini root
file system with docker + docker compose (dockerd keeps running through an update of ThixDock, its log is `engine\dockerd.log`; a stop is
graceful: SIGTERM, then terminate; served also on `\\.\pipe\docker_engine` in message mode for the docker CLI, where – like Docker Desktop –
`docker run -v C:\src:/app` and compose binds with Windows folders work: the bridge translates them to /mnt/c/…; its daemon.json is edited in
Settings › Engine; `docker`, `docker compose` and `docker buildx` for terminals come from DockerToolsService);
macOS = a Colima machine "thixdock". Besides it every engine of this computer (Docker Desktop, a Docker service, Colima, OrbStack, Rancher,
Podman, DOCKER_HOST; on Windows `EngineService.PipeTargets`: Docker Desktop through its own pipe `dockerDesktopLinuxEngine`, `docker_engine`
only when neither Docker Desktop nor the ThixDock engine serves it; **added local engines** – the quick add "Lokale Engine hinzufügen",
`LocalEngineService`, settings of the device `AppSettings.LocalEngines`, never synced – keep their name in the list while they do not run and
have the key of the found one) and saved connections to other computers (SSH via `docker system dial-stdio`, TCP, TCP+TLS) or to an **environment of a
MatDock** (sibling repository `../MatDock`, the web Docker manager: the computer signs in in the browser like ThixPaper at MatPaper – `device/start`,
`device/poll`, its own key `mdk_…` per device, only MatDock's administrators –, and MatDock relays `docker system dial-stdio` of the environment's
host through a WebSocket, `/api/v1/device/environments/{id}/docker`; one connection = one environment). **MatCloud** (the
cloud of all Thix apps, sibling repository `../MatCloud`, app id `dock`, the **general sync**, no module of its own) keeps connections, registry
accounts (never a password), templates and stacks the same on every device. UI in **German and English** (MatDesign docs/LANGUAGES.md): the system decides,
the setting Sprache/Language (Einstellungen › Allgemein) overrides it at the next start; code, comments and identifiers English.
The sign-in at MatCloud starts with `https://matcloud.info` (`SyncService.DefaultServerUrl`) while no cloud was used yet; the address used before stays, also after signing out.

Stack: **.NET 10**, C#. Desktop: **Avalonia 11.3** with **MatDesktop** (the desktop toolkit of MatDesign: Fluent in the colours of the tokens,
title bar, menu, tray, setup window), **AvaloniaEdit 11.4** (logs, outputs, inspect), SQLite (Microsoft.Data.Sqlite). The Docker Engine API is
spoken by ThixDock's own client (no Docker.DotNet, no docker CLI needed). The terminal emulator is ThixGate's (TerminalBuffer + TerminalView).
The app follows MatDesign's rules DESK, TRAY and SETUP. The scaffolding (setup, updates, autostart, tray, self test, snapshots, CI) comes from
ThixScribe.

## Build / run / test

- `dotnet build ThixDock.slnx` – expected: 0 warnings, 0 errors. On Windows the projects target `net10.0-windows10.0.19041.0`, elsewhere
  `net10.0` (`DesktopTargetFramework` in `Directory.Build.props`).
- `dotnet test tests/ThixDock.Tests` – everything runs against the **demo engine** (`DemoEngine`, an engine in memory: stacks "shop" and
  "monitoring", single containers, images, volumes, networks, logs, stats, a tiny shell): `CoreTests` (containers, run, images, volumes, networks,
  stacks, connections, registries, templates, the permission checks, the JSON streams, .dockerignore, the Alpine release file), `SyncTests` (two
  computers against `FakeCloud`), `UiTests` (title bar, the container list with toolbar and grouping, buttons, the run form with its errors, the
  details with logs, stats, terminal and inspect, every page light/dark with the keys, the snapshot, version, tray, colours, the copies), the page
  tests `ImagesPageTests`, `VolumesNetworksPageTests`, `StacksTemplatesPageTests`, `EnginesRegistriesPageTests`, the tests of the review fixes
  (`ClientFixTests`: pipe bridge, process connections, TLS, an engine that hangs (an ordinary call ends after 30 s, on every way to it), DOCKER_HOST, pull progress,
  old engines; `EngineFixTests`; `BusinessFixTests`; `UiFixTests`), `ContainerFilesTests` (files of containers and volumes, helpers, mount links, kill, rm -v, Speichern only on Übersicht), `BindMountTests`
  (Windows folders in binds: paths, CreateBody per engine, SpecOf, the pipe relay with a fake engine: keep-alive, chunked, upgrade, byte-identical),
  `LogsStatsTests` (stack logs, ANSI colours, CPU/memory in the list), `ModernBuildTests` (build arguments, stage, platform, labels, the Dockerfile's
  stages and BuildKit features), `EngineToolsTests` (docker programs with checksums and PATH, daemon.json, start/stop policy), `UiRulesTests` (toolbars,
  button order, hidden deletes, one page per volume/network, auto update needs the checks), `CoreRulesTests` (no IO in the UI, --configure policy,
  Mac first start and LaunchAgent, update attempts, sync wake-up and DisableCloud, the delete race, Keychain via stdin), the second review's
  `ReviewFixesFilesTests`, `ReviewFixesToolsTests`, `ReviewFixesCoreTests`, `ReviewFixesLogsTests`, `ReviewFixesBuildTests`, `LocalEngineTests` (the engines behind the named pipes), `AddLocalEngineTests` (the quick add: addresses, offers, keys, policy, page), `MatDockTests` (a
  MatDock in memory: the sign-in in the browser, environments, connections of the kind MatDock with the key only on the device, the last one
  disconnects, no compose up there, the tunnel to a small engine of the test – keep-alive, message borders, half close, MatDock's reasons –, the form), `LargeEngineTests` (what a big real engine showed: exec events
  of health checks, untagged images, grouped pages) and
  `PlatformTests` (setup, autostart, updates), `LanguageTests` (every window of the snapshots, each tab of it, in English: no German word);
  `EngineEndToEndTests` (opt-in, only reading calls) runs the client against a real engine:
  `THIXDOCK_E2E_ENGINE=npipe:////./pipe/docker_engine` (or unix://, tcp://, ssh://). `MatDockLiveTests` (opt-in, never in CI) runs ThixDock
  against a real throw-away MatDock: `THIXDOCK_E2E_MATDOCK=http://host:port` (image in Development mode with
  `MatDock__Environments__EnsureLocal=true`, its environment a dind engine – never a shared engine; account `THIXDOCK_E2E_MATDOCK_USER` /
  `_PASSWORD`, default the test account): sign-in with "Allow" in MatDock's page, environments, tunnel, pull/run, the folder list in a container,
  on Windows the real download of the docker programs and `docker run -v C:\…` through EngineBridge (arrives as /mnt/c/…), disconnect.
  `THIXDOCK_SCREENSHOTS=<folder>` keeps the screenshots. Tests never touch a real engine, WSL,
  the Keychain, the registry or LaunchAgents (`TestData`; the engines found on this computer and the installed ones are given:
  `EngineService.DetectForTests`, `LocalEngineService.InstalledForTests`).
- **UI tests** (`[AvaloniaFact]`) run on the UI thread, so the app goes on only when the test lets it: through `Settle` and `WaitUntil` of `UiLoop`
  (`using static ThixDock.Tests.UiLoop;`), never through a pump of their own. `Dispatcher.RunJobs` looks at the timers only after a job it ran: in a window at
  rest no `DispatcherTimer` fired, and the rounds of CPU and memory stood still in the test (never in the app). `TestData` begins and ends every test:
  it waits until the app of the UI test before is gone, and closes the windows a test left (`UiTestApp`; `UiTestAppTests` holds both). An error of
  late work may not break the take-down of a test's app: every UI test after it would fail with "fonts:SystemFonts" or wait forever.
- `THIXDOCK_DEMO=1` lists the demo engine in a development run (pictures, trying the UI without Docker).
- **Snapshots:** `dotnet run --project src/ThixDock -- --snapshot docs/images [--language en]` draws every window headless (light, dark, 1x, natural size) against
  the demo engine with `SampleData` (connections, registries, templates, the stack "blog") and pinned clock 30.11.2026 14:32, version 1.0.0,
  computer ANNA-PC: `setup-*`, `main-{overview,containers,container,logs,stats,terminal,run,images,image,image-layers,pull,volumes,volume,
  networks,network,stacks,stack,templates,template,engines,connection,connection-matdock,local-engine,registries,registry,files,build,hub-search,volume-data,volume-new,
  network-new,stack-logs,settings,engine-settings,cloud,cloud-code,about,folded}`, `toast`, `tray-icon-{windows,macos}`. A new page: add it to `Snapshot.cs`
  (and `FileNames`) – and look at the pictures. A path in a picture never names the user drawing it (the build sample lies in a folder of its own,
  thixdock-snapshot-<random>, in PublicDocuments or /Users/Shared; only what the snapshot created is deleted).
- `ThixDock.exe --self-test <report>` checks the published (trimmed) program: JSON, SQLite, the Docker client against the demo engine (run,
  logs, stats, terminal), the token store, COM shortcut, every window. CI runs it after every Windows publish.
- **The MatCloud contract** (`src/ThixDock.Core/MatCloud/`) is a COPY: never edit it here. Change it in MatCloud and copy it again with
  `node ../MatCloud/tools/contract-copy.js src/ThixDock.Core`; `UiTests.The_copy_of_the_MatCloud_contract_is_unchanged` holds it.
- **Texts: German and English.** Every text a person reads is a pair, German first: `T("Speichern", "Save")` / `F("{0} Container", "{0} containers", n)` in
  `src/ThixDock` (global static using of `MatDesktop.MatLanguage`), the same in `src/ThixDock.Core` (`CoreLanguage`: messages of BusinessException, status texts,
  progress, the setup's steps), `{mat:T 'Speichern', 'Save'}` in AXAML (a text with a backslash – a pipe or registry path – is set from the code behind).
  `App.ApplyLanguage` (in `App.Initialize`, from `AppSettings.Language`; `App.LanguageForTests` first) sets the cultures of the process; `Program.Main` starts
  with `MatRestart.WaitForPrevious`; „Jetzt neu starten“ of the row is `App.Restart`. Dates and numbers follow the culture (`Ui.FormatTime`, `FormatSize` …:
  de-DE in German as before). A text kept once per process must be a property (`=>`), never `{ get; } =` (it would keep the language of the first reader).
  Data stays as it is: names and output of the engine (states as Docker reports them, logs, inspect, events, compose output), the demo world, the sample
  connections/templates/stacks/registries (`SampleData`, found by name), log lines, problem reports, command lines and scripts, MatDock's own words („Allow“).
  Never change the German text of a pair without the tests (they read German: `GermanTexts` pins words and de-DE formats; `THIXDOCK_TEST_SYSTEM_CULTURE=en-US`
  plays an English CI runner – run the tests once with it before a push); `LanguageTests` reads every window of the snapshots (`Snapshot.LookForTests`) in
  English and fails for a German word. Snapshots: `--language en` draws them in English (German without it); the self test runs in German.
- **MatDesktop** (`src/ThixDock/MatDesktop/`) is a COPY from MatDesign (0.6.8): never edit it here; `UiTests.The_copy_of_MatDesktop_is_unchanged`.
  The menu of the program on macOS (MatAppMenu: `DisableDefaultApplicationMenuItems = true` in the `MacOSPlatformOptions` of `Program.BuildAvaloniaApp` – not `UseMatAppMenu()`, which those options would undo – and `MatAppMenu.Install` in `App.Initialize`): „Über ThixDock“ opens the About page, „Einstellungen …“ (⌘,) the settings page (both through `ShowMainWindow`, also when the window is hidden); „ThixDock beenden“ (⌘Q) = `ExitApplication`, the tray's Beenden.
- Icons: `cd tools && npm install && node render-icons.js` renders `branding/*.svg` into `branding/png` and `src/ThixDock/Assets`
  (see branding/README.md). The logo is also in MatCloud (`src/MatCloud/wwwroot/img/apps/thixdock*`).
- `THIXDOCK_DATA_DIR=<folder>` runs an own instance with its own data.
- `scripts/package-macos.sh` builds `ThixDock.app` (Dock icon, ad-hoc signature), the update zip and the dmg. Whether the app shows in the
  Dock is not in Info.plist: "Anwendung ins Tray minimieren" decides at run time (`TrayBehavior`).
- **Linux** (x86-64): `scripts/package-linux.sh` builds `ThixDock-linux-x64.tar.gz` with its `install.sh` (no root,
  `~/.local/opt/ThixDock`; the app's own values in `scripts/linux-app.conf`), `scripts/smoke-linux.sh` installs and starts it on an empty
  desktop in the CI job `linux`. It uses the Docker of the system: no engine of its own (`ThixEngineService.IsSupported`), so no Engine
  tab either and no word about that engine (`EngineService.NoEngineMessage`: install Docker or connect to another computer). It finds Docker without root rights
  (`$XDG_RUNTIME_DIR/docker.sock`), the service, Docker Desktop and Podman (`EngineService.SocketPlaces`); a socket this user may not use names the
  command for the group `docker` instead of "out of reach". `THIXDOCK_LIVE_STATUS=<text>` checks the first real engine of a Linux. The three scripts and `LinuxApp.cs` are COPIES from MatLauncher (`tools/linux`; package, places and limits: its
  docs/LINUX.md): never edit them here, change them there and run `node tools/linux/copy.mjs ../ThixDock`.

## Map

```
src/ThixDock.Core     (no UI) models, business layer (static classes), infrastructure, native code
  MatCloud/            COPY of MatCloud's contract 1.11.0 (CloudApps.Dock, the general sync SyncContract, MatCloudClient, sign-in DTOs, CloudHandoff)
  Models/              Engines (EngineSource, EngineState, EngineTarget, EngineStatus), EngineOverview (+ CleanupOptions/Result), ThixEngine (ThixEngineState,
                       EngineRequirements), StackOverview, NetworkDetails, VolumeDetails, SyncStatus (+ CloudState), Updates (UpdateManifest, UpdatePackage,
                       UpdateCheckResult), DataChange, ContainerTerminal (an exec -it: its stream, resized through ContainerService), ContainerFiles
                       (FileEntry, FileKind, FileChange, FileListing, PathStat), BuildInput (+ BuildRequest, DockerfileFacts, BuilderKind), LogLine (+ Source:
                       the service in a merged stack log),
                       LocalEngine (+ LocalEngineInput, LocalEngineCandidate: an added engine of this computer, in the settings), DockEntity (Id, CreateDate, UpdateDate, SyncState – the base of every own row) with EngineConnection (+ ConnectionKind,
                       ConnectionInput; MatDock: Host = MatDock's address, EnvironmentId + EnvironmentName), MatDock.cs (MatDockDeviceStart,
                       MatDockDeviceToken, MatDockEnvironment(s)), RegistryAccount (+ RegistryInput), RunTemplate, StackDefinition (+ StackInput); RunSpec (+ PortMapping,
                       EnvironmentVariable, MountSpec, RestartPolicy); Docker.cs (ContainerInfo, ContainerDetails, ContainerStats, LogLine, ImageInfo,
                       ImageDetails, ImageLayer, HubImage, PullProgress, VolumeInfo/Input, NetworkInfo/Input, EngineInfo, DiskUsage, EngineEvent,
                       PruneResult), DataPalette, AppSettings (+ CloudSettings; the main window WindowX / WindowY /
                       WindowWidth / WindowHeight / WindowMode – MatDesktop's MatWindowPlacement, only SettingsService.Remember writes it), BusinessException
  Business/            EngineService (the engines: this computer's, the ThixDock engine, connections, demo; the chosen one; the loop: info, events →
                       EngineEvents, retry; UseAsync turns failures into German), LocalEngineService (the quick add: Candidates = found + installed, Add, Create/Update/Remove,
                       ParseAddress – a pipe on Windows in the spelling found (Windows ignores case; EngineService.SameEndpoint compares so), a socket elsewhere, never another computer –, TestAsync; LockConfiguration), ThixEngineService (WSL distribution / Colima machine: requirements,
                       install, start, stop, restart – a person's start/stop checks AccessPolicy.EnsureEngineStartStopAllowed, the app's own start and
                       StopOnExit follow the device's settings –, remove, the pipe bridge, daemon.json: read, ValidateDaemonConfig, write via
                       dockerd --validate, restart – daemon.json.bak, restored when dockerd does not come up), AccessGuard (every change: ReadOnlyEngines, read-only connections) + DockerMessages,
                       ContainerService (list – without ThixDock's helpers –, details, start/stop/kill/…, remove with volumes, run = pull + create + start,
                       Validate, CreateBody(spec, engine): on the ThixDock engine of Windows a drive folder of a bind becomes its WSL path, SpecOf maps
                       back; logs, stats, MeasureAsync: one stats measurement per running container, at most 4 at a time; terminal + ResizeTerminalAsync),
                       ContainerFileService (the files of a running container: sh+stat listing, tar-header fallback, docker diff, download/upload/read/
                       delete, bind mount → host folder; engine names go through EnginePath – never trimmed or rewritten, "."/".." refused –, typed paths through
                       NormalizePath; downloads and exports land in a .thixdock-part file first and replace the target only when complete), TarFiles,
                       ImageService (pull/push with the registry's account, tag, remove, search, prune; ImageService.Build.cs: CheckBuild – folder,
                       Dockerfile, tag, stage, platform, build argument names, labels –, ParseDockerfile; `ImageService.Builder` is the one switch to
                       BuildKit, classic builder for now: BuildKit over the plain API needs a session never verified), VolumeService (+ .Data: browse/
                       download/export/import/clone/empty through a busybox helper labelled thixdock.helper=true and thixdock.helper.owner, never listed, always
                       removed; a leftover is an own idle helper or a foreign/unowned one stopped for 24 h; container prune leaves helpers out), DockerToolsService (docker, compose, buildx: check, install with SHA-256 from download.docker.com and the
                       GitHub releases into %LOCALAPPDATA%\Programs\ThixDock\bin + the user PATH, remove on uninstall; macOS brew + cliPluginsExtraDirs),
                       AppLifecycle (the end of the app: engine, sync, database),
                       NetworkService (CreateBody: address space only where the driver has one), SystemService (overview, disk usage, clean-up),
                       StackService (+ ComposeRunner: compose up in WSL / over SSH / with the local docker – never on an environment of MatDock,
                       CanDeployOn –; start/stop/down through the API), StackLogs
                       (ReadLogsAsync: the logs of all containers of a stack merged by time, each line with its service; containers that start meanwhile
                       join via since),
                       TemplateService, ConnectionService (SSH, TCP, TLS, MatDock: the sign-in is checked before the environment; the last
                       connection of the device to a MatDock forgets and disconnects its key), MatDockService (the sign-in in the browser, the
                       environments, Normalize/CheckAddress, the key per address through SecretService – KeyOf goes to the transport –, ForgetIfUnused),
                       RegistryService (+ SecretService: passwords only on the device), SampleData, CommandLine,
                       DataEvents + EngineEvents (without the exec/attach/resize events of a container's own processes: health checks send ten a second), DockSyncItems, SyncService
                       (a local change wakes it after 300 ms; DisableCloud is checked in every pass), SettingsService, AccessPolicy, AutostartService, InstallService,
                       InstallerOptions, UpdateService, MacAppBundle
  Infrastructure/      Docker/ (DockerEndpoint + transports: named pipe, Unix socket, TCP, TLS with ca/cert/key.pem, processes for ssh and wsl
                       (docker system dial-stdio), MatDockTransport (a WebSocket per connection to MatDock's tunnel with the device key – handed in
                       by DockerTransports.Create, never in the endpoint –; WebSocketTunnelStream: zero-byte reads, half close, MatDock's close reason
                       = LastError); DockerClient (+ .Containers, .Images, .Resources, .Archive: archive stat/get/put, changes, exec without a
                       terminal, wait): the Engine API, JSON streams, hijacked exec; JsonRead; DemoEngine (+ .Files: the files of the demo world); EngineBridge
                       + RequestRelay (rewrites only POST /containers/create – Windows folders of binds –, everything else and every upgraded connection
                       byte for byte); WslPaths (drive folders ↔ /mnt/<drive>)), MatDockClient (MatDock's device API: start, poll, environments,
                       key; HandlerForTests), DockerIgnore, UserPath (HKCU PATH + WM_SETTINGCHANGE), LocalWriteStream (a write error of this computer is
                       no engine that does not answer), DockStore (SQLite dock.db: one table per EntityKind – SyncId, Name, Data = JSON,
                       ClientUpdateDate, SyncState + the audit columns; tombstones for the cloud), ProcessRunner, SettingsStore, TokenStore (DPAPI /
                       Keychain), CloudClient, AppPaths, AppInfo, AppClock, Log, ProblemReports
  Terminal/            TerminalBuffer, TerminalPalette (copied from ThixGate), AnsiText (SGR colours of logs → styled pieces, other escapes stripped)
  Platform/            FileSystemActions, WindowActivation, Windows/ShellLink, Mac/ObjC, Mac/MacTrash
src/ThixDock          (Avalonia app)
  App / Program        start-up, setup mode, single instance, tray, sync, the engine loop and the ThixDock engine, notifications (TRAY-04: a container
                       that ended with an error nobody asked for)
  TrayBehavior         "Anwendung ins Tray minimieren" (AppSettings.MinimizeToTray, installer.json `minimizeToTray` – on by default, autostart off –,
                       `--minimize-to-tray=yes|no`, the setup's option "tray", Einstellungen › Allgemein): on – the tray icon, the X hides the window,
                       a start in the background stays hidden, macOS: in the Dock only while the window is open (NSApplication activation policy,
                       objc) –; off – no tray icon, closing ends ThixDock like "Beenden" (MainWindow.ExitRequested → App.ExitApplication, the engine
                       stops as StopEngineOnExit says), every start shows the window, an ordinary Dock app; ApplyTrayIcon on SettingsService.Changed
                       (the TrayIcon object stays: notifications are MatNotification windows). The same option in every Thix app (MatLauncher asks it).
  MainWindow           starts where it was (MatWindow.RestorePlacement: off the screens connected now centred in its default size, maximised or full
                       screen again on the screen where it was – else the primary one – with normal bounds that fit; PlacementChanged →
                       SettingsService.Remember); MatTitleBar (the engine shown in the middle: state, version, a menu to switch), MatNav: Übersicht, Container, Images, Volumes,
                       Netzwerke, Stacks, Vorlagen, Engines, Registries, Einstellungen; foot: cloud state, version = About; IEnginePage.Refresh (F5) and
                       IEnginePage.Leave (another page or the tray ends the streams of a page)
  Pages/               OverviewPage (the numbers first, then the disk usage: system/df takes seconds on a big engine, one
                       measurement serves a minute of reloads), ContainersPage (CPU and Speicher of the running containers, totals beside the count, measured in the background
                       one round at a time while the list shows; "Einzelne Container" heading; + ContainerDetailView: tabs Übersicht | Logs | Statistik |
                       Terminal | Dateien | Inspect, Speichern only on Übersicht, Beenden erzwingen; RunForm +
                       RunSpecEditor: tabs Allgemein | Ports | Umgebung | Volumes | Netzwerk | Erweitert), ImagesPage (+ ImageDetailView: Übersicht |
                       Schichten | Inspect; PullForm, TagForm, BuildForm: Allgemein | Argumente | Labels | Ausgabe, HubSearchView with ListToolbar), VolumesPage
                       (+ VolumeDetailView, the one page of a volume: new = Allgemein | Optionen | Labels + Anlegen (VolumeDetailView.New.cs), existing =
                       Übersicht | Daten | Inspect with Exportieren, Importieren, Klonen, Leeren … Löschen; VolumePruneDialog), NetworksPage (+ NetworkDetailView,
                       the one page of a network: new = Allgemein | Adressen | Labels + Anlegen, existing = Übersicht | Container | Inspect … Löschen – none
                       for bridge/host/none), FileBrowserView (one file browser for containers and volumes), StacksPage (+ StackForm: Allgemein | Compose |
                       Umgebung | Container | Logs | Ausgabe), TemplatesPage (+ TemplateForm: Vorlage + the tabs of RunSpecEditor), EnginesPage (+ ThixEngineCard, ConnectionForm:
                       Allgemein | Zugang – for MatDock the address instead of the computer and MatDockAccess on Zugang: Im Browser anmelden, the code,
                       the environment –, LocalEngineForm: the quick add as tiles + an own address; an added engine with Speichern … Entfernen), RegistriesPage (+ RegistryForm), SettingsPage (Allgemein | Engine – with DaemonConfigSection and
                       DockerToolsSection – | Container | Cloud | Updates | Erweitert), AboutPage
  Controls/            ListToolbar (search, filter, sort, extras), DataTable (+ TableColumn, TableGroup, Pager – pages count rows, not headings; a
                       group going on over the next page repeats its heading –; cells Text/TwoLines/Badge),
                       PageLayout (List, Form, Header, Tab, buttons, ShowError) + FormFields, ActionBar (one line: buttons lose their words from the right when needed), RowsEditor (+ Editors: KeyValues, Ports, Mounts),
                       StatePill, LogView (AvaloniaEdit; ANSI colours through a colourizer, sources of a merged log in DataColors), LogPanel (the bar of every live
                       log: Suchen, Zeiten zeigen, Mitlaufen, Kopieren, Leeren + LogView), FileDialogs (save/open pickers, AnswerForTests), LineChart, TerminalView + TerminalKeys (ThixGate's), SegmentedBar, StatTile, TilePanel,
                       BarChart, ChartPaint, DataColors, ActionBar, IconLabel, InfoBar, FormErrors
  Tray/ Setup/ Dialogs/  TrayIcon (the engine, start/stop the ThixDock engine, running containers, run a container), ThixDockSetup, ConfirmDialog (optional check box
                       and icon), NameDialog, ProblemReportDialog
  Texts                the words of the model values (German and English pairs), Ago
tests/ThixDock.Tests  CoreTests, SyncTests, UiTests, PlatformTests; FakeCloud = MatCloud's general sync in memory
```

## Conventions

- **Microsoft C# coding conventions**, file-scoped namespaces, `_camelCase` fields, human-readable names, early returns, little nesting.
- **Business layer = static classes** (records and enums live in Models, helpers with state in Infrastructure). UI never touches DockStore, the
  Docker client, files, processes, registry or HTTP (opening a folder or address: FileSystemActions in Core); validation **and permission
  checks** (AccessGuard, AccessPolicy) live in the business layer. Errors are `BusinessException(message, field)`; forms show them at the
  `MatFormField` whose `FormErrors.Field` is that field (`PageLayout.ShowError` also switches to its tab).
- Every call to an engine goes through `EngineService.UseAsync`; every change first through `AccessGuard.EnsureWritable()` (policy
  ReadOnlyEngines, connections marked "Nur ansehen").
- **Relational rules** (SQLite): PascalCase tables/columns, key `Id` (64 bit), `CreateDate`, `CreateUserId`, `UpdateDate`, `UpdateUserId`,
  `UpdateState` (0 deleted, 1 created, 2 updated); `SyncId` is the GUID in the cloud; tombstones until the cloud has them.
- **Sync rules:** general sync of MatCloud, app `dock`; collections `connections`, `registries`, `templates`, `stacks`; last writer wins by
  UpdatedAt; deletes always leave a tombstone (also while signed out). **No secret goes to the cloud:** registry passwords live in SecretService
  (DPAPI / Keychain) per device and are bound to their server; the key of a MatDock too (bound to its address, every device signs in itself);
  key files and certificate folders are paths of each device (`AppSettings.ConnectionFiles`, never in the synced record). Never log passwords,
  tokens, environment values or compose files.
- **UI rules:** toolbar above lists (search, filter, sort) – `ListToolbar`; tables with `DataTable` (pagination below when there is more than one
  page); actions below, left-aligned, positive to negative, delete with a gap (`PageLayout.Delete()`); a list page and one create/update page with
  delete (volumes and networks cannot be changed: their one page creates them and then shows them); tabs for areas of one item; hide what does not apply
  (a delete that can never apply is hidden, not disabled: Docker's own networks; Speichern only on the tab it saves) (address space of a network driver without one, the fields of another connection
  kind, the restart choice of a container that removes itself, the macOS resources on Windows); cards keep their distance; About from the version
  bottom left; no command palette. **Chrome colours only from MatDesktop's theme** (`Mat.*` resources, `Themed(...)`); the one value ThixDock gives
  is its accent `#0E7490`. Chart colours are the palette in `DataPalette` through `DataColors`; never colour alone (a state has its word).
  `UiTests.No_window_writes_a_colour_of_its_own` holds the UI project to it. Several instances of a page must work.
- **Platforms:** one code base; differences behind `OperatingSystem.IsWindows()/IsMacOS()`. macOS cannot be checked from Windows: CI builds
  and tests it, the owner tries it on a Mac.
- Edit text files with the editor tools (UTF-8): Windows PowerShell 5.1 `Get-Content`/`Set-Content` double-encode umlauts.

## Versioning, branches, CI

- `Directory.Build.props` holds major/minor. CI sets `Channel`, `BuildNumber` (GitHub run number), `BuildDate`: release
  `0.1.42-20261201` (main), nightly `nightly-43-20261201` (dev), local `local-20261201` (everything else).
- Branches: `main` = release, `dev` = nightly. **Commits are authored by Matthias Schmoldt only – no co-author trailers, no other
  names, no "generated with" lines.**
- `.github/workflows/desktop.yml` (every branch – others build local packages as artifacts only): Windows (test, publish win-x64 single file =
  `ThixDockSetup.exe`, self test), macOS on the Intel runner `macos-15-intel` (test, publish osx-arm64 + osx-x64, `package-macos.sh` → dmg/zip),
  Linux (test, publish linux-x64, `package-linux.sh` → tar.gz, `smoke-linux.sh`) – every test step with `timeout-minutes: 25` and
  `--blame-hang-timeout 8m` (`WorkflowTests`): a test that hangs is named and ends the job –, publish on main/dev (manifest `thixdock-update.json` with `installer`, rolling releases `release-channel` / `nightly-channel`: build-named
  copies first – the dmg too, because the store on thixapps.de links the manifest's zip as .dmg –, then the fixed names, the manifest last; versioned release `v<version>` on main). `scripts/update-channel.sh` does the channel: an older run never publishes over a
  newer channel, and the clean-up never deletes what the manifest in the release names.
- **Never test against the Docker Desktop of the owner's machine** (many sessions share it; parallel test runs crashed it): DemoEngine and fakes. GitHub Actions must be enabled for the repository
  (Settings › Actions › General) before the first push builds anything.
- MatCloud knows the app id `dock` since contract 1.11.0.
