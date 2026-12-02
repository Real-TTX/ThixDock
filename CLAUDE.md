# CLAUDE.md

Guidance for working in this repository. Keep it in sync with the code: update it whenever architecture, interfaces or conventions change.

## What ThixDock is

A **Docker manager for Windows and macOS** – an alternative to Docker Desktop (desktop app with a window and a tray / menu bar icon): the
**containers** (grouped by compose stack; start, stop, restart, pause, delete, logs live, stats of the last minute, a **terminal** in the container,
inspect), **images** (pull with progress, tag, push, delete, search Docker Hub, build from a folder), **volumes**, **networks**, **stacks**
(compose projects: kept in ThixDock, deployed with `docker compose` where the engine lives), **templates** (saved "run a container" forms),
**engines** and **registries**. Its own engine, the **ThixDock engine**: Windows = a WSL 2 distribution "ThixDock" from Alpine's mini root
file system with docker + docker compose (dockerd keeps running through an update of ThixDock, its log is `engine\dockerd.log`; a stop is
graceful: SIGTERM, then terminate; served also on `\\.\pipe\docker_engine` in message mode for the docker CLI);
macOS = a Colima machine "thixdock". Besides it every engine of this computer (Docker Desktop, a Docker service, Colima, OrbStack, Rancher,
Podman, DOCKER_HOST; on Windows `EngineService.PipeTargets`: Docker Desktop through its own pipe `dockerDesktopLinuxEngine`, `docker_engine`
only when neither Docker Desktop nor the ThixDock engine serves it; **added local engines** – the quick add "Lokale Engine hinzufügen",
`LocalEngineService`, settings of the device `AppSettings.LocalEngines`, never synced – keep their name in the list while they do not run and
have the key of the found one) and saved connections to other computers (SSH via `docker system dial-stdio`, TCP, TCP+TLS). **ThixCloud** (MatCloud, the
cloud of all Thix apps, sibling repository `../MatCloud`, app id `dock`, the **general sync**, no module of its own) keeps connections, registry
accounts (never a password), templates and stacks the same on every device. UI language German; code, comments and identifiers English.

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
  (`ClientFixTests`: pipe bridge, process connections, TLS, DOCKER_HOST, pull progress, old engines; `EngineFixTests`; `BusinessFixTests`;
  `UiFixTests`), `LocalEngineTests` (the engines behind the named pipes), `AddLocalEngineTests` (the quick add: addresses, offers, keys, policy, page), `LargeEngineTests` (what a big real engine showed: exec events
  of health checks, untagged images, grouped pages) and
  `PlatformTests` (setup, autostart, updates); `EngineEndToEndTests` (opt-in, only reading calls) runs the client against a real engine:
  `THIXDOCK_E2E_ENGINE=npipe:////./pipe/docker_engine` (or unix://, tcp://, ssh://). `THIXDOCK_SCREENSHOTS=<folder>` keeps the screenshots. Tests never touch a real engine, WSL,
  the Keychain, the registry or LaunchAgents (`TestData`; the engines found on this computer and the installed ones are given:
  `EngineService.DetectForTests`, `LocalEngineService.InstalledForTests`).
- `THIXDOCK_DEMO=1` lists the demo engine in a development run (pictures, trying the UI without Docker).
- **Snapshots:** `dotnet run --project src/ThixDock -- --snapshot docs/images` draws every window headless (light, dark, 1x, natural size) against
  the demo engine with `SampleData` (connections, registries, templates, the stack "blog") and pinned clock 30.11.2026 14:32, version 1.0.0,
  computer ANNA-PC: `setup-*`, `main-{overview,containers,container,logs,stats,terminal,run,images,image,image-layers,pull,volumes,volume,
  networks,network,stacks,stack,templates,template,engines,connection,local-engine,registries,registry,settings,engine-settings,cloud,cloud-code,about,folded}`, `toast`, `tray-icon-{windows,macos}`. A new page: add it to `Snapshot.cs`
  (and `FileNames`) – and look at the pictures.
- `ThixDock.exe --self-test <report>` checks the published (trimmed) program: JSON, SQLite, the Docker client against the demo engine (run,
  logs, stats, terminal), the token store, COM shortcut, every window. CI runs it after every Windows publish.
- **The MatCloud contract** (`src/ThixDock.Core/MatCloud/`) is a COPY: never edit it here. Change it in MatCloud and copy it again with
  `node ../MatCloud/tools/contract-copy.js src/ThixDock.Core`; `UiTests.The_copy_of_the_MatCloud_contract_is_unchanged` holds it.
- **MatDesktop** (`src/ThixDock/MatDesktop/`) is a COPY from MatDesign (0.2.0): never edit it here; `UiTests.The_copy_of_MatDesktop_is_unchanged`.
- Icons: `cd tools && npm install && node render-icons.js` renders `branding/*.svg` into `branding/png` and `src/ThixDock/Assets`
  (see branding/README.md). The logo is also in MatCloud (`src/MatCloud/wwwroot/img/apps/thixdock*`).
- `THIXDOCK_DATA_DIR=<folder>` runs an own instance with its own data.
- `scripts/package-macos.sh` builds `ThixDock.app` (Dock icon, ad-hoc signature), the update zip and the dmg.

## Map

```
src/ThixDock.Core     (no UI) models, business layer (static classes), infrastructure, native code
  MatCloud/            COPY of MatCloud's contract 1.11.0 (CloudApps.Dock, the general sync SyncContract, MatCloudClient, sign-in DTOs, CloudHandoff)
  Models/              LocalEngine (+ LocalEngineInput, LocalEngineCandidate: an added engine of this computer, in the settings), DockEntity (Id, CreateDate, UpdateDate, SyncState – the base of every own row) with EngineConnection (+ ConnectionKind,
                       ConnectionInput), RegistryAccount (+ RegistryInput), RunTemplate, StackDefinition (+ StackInput); RunSpec (+ PortMapping,
                       EnvironmentVariable, MountSpec, RestartPolicy); Docker.cs (ContainerInfo, ContainerDetails, ContainerStats, LogLine, ImageInfo,
                       ImageDetails, ImageLayer, HubImage, PullProgress, VolumeInfo/Input, NetworkInfo/Input, EngineInfo, DiskUsage, EngineEvent,
                       PruneResult), DataPalette, AppSettings (+ CloudSettings), BusinessException
  Business/            EngineService (the engines: this computer's, the ThixDock engine, connections, demo; the chosen one; the loop: info, events →
                       EngineEvents, retry; UseAsync turns failures into German), LocalEngineService (the quick add: Candidates = found + installed, Add, Create/Update/Remove,
                       ParseAddress – a pipe on Windows in the spelling found (Windows ignores case; EngineService.SameEndpoint compares so), a socket elsewhere, never another computer –, TestAsync; LockConfiguration), ThixEngineService (WSL distribution / Colima machine: requirements,
                       install, start, stop, remove, the pipe bridge), AccessGuard (every change: ReadOnlyEngines, read-only connections) + DockerMessages,
                       ContainerService (list, details, start/stop/…, run = pull + create + start, Validate, CreateBody, SpecOf, logs, stats, terminal),
                       ImageService (pull/push with the registry's account, tag, remove, search, prune, build with .dockerignore), VolumeService,
                       NetworkService (CreateBody: address space only where the driver has one), SystemService (overview, disk usage, clean-up),
                       StackService (+ ComposeRunner: compose up in WSL / over SSH / with the local docker; start/stop/down through the API),
                       TemplateService, ConnectionService, RegistryService (+ SecretService: passwords only on the device), SampleData, CommandLine,
                       DataEvents + EngineEvents (without the exec/attach/resize events of a container's own processes: health checks send ten a second), DockSyncItems, SyncService, SettingsService, AccessPolicy, AutostartService, InstallService,
                       InstallerOptions, UpdateService, MacAppBundle
  Infrastructure/      Docker/ (DockerEndpoint + transports: named pipe, Unix socket, TCP, TLS with ca/cert/key.pem, processes for ssh and wsl
                       (docker system dial-stdio); DockerClient (+ .Containers, .Images, .Resources): the Engine API, JSON streams, hijacked exec;
                       JsonRead; DemoEngine; EngineBridge), DockStore (SQLite dock.db: one table per EntityKind – SyncId, Name, Data = JSON,
                       ClientUpdateDate, SyncState + the audit columns; tombstones for the cloud), ProcessRunner, SettingsStore, TokenStore (DPAPI /
                       Keychain), CloudClient, AppPaths, AppInfo, AppClock, Log, ProblemReports
  Terminal/            TerminalBuffer, TerminalPalette (copied from ThixGate)
  Platform/            FileSystemActions, WindowActivation, Windows/ShellLink, Mac/ObjC, Mac/MacTrash
src/ThixDock          (Avalonia app)
  App / Program        start-up, setup mode, single instance, tray, sync, the engine loop and the ThixDock engine, notifications (TRAY-04: a container
                       that ended with an error nobody asked for)
  MainWindow           MatTitleBar (the engine shown in the middle: state, version, a menu to switch), MatNav: Übersicht, Container, Images, Volumes,
                       Netzwerke, Stacks, Vorlagen, Engines, Registries, Einstellungen; foot: cloud state, version = About; IEnginePage.Refresh (F5) and
                       IEnginePage.Leave (another page or the tray ends the streams of a page)
  Pages/               OverviewPage (the numbers first, then the disk usage: system/df takes seconds on a big engine, one
                       measurement serves a minute of reloads), ContainersPage (+ ContainerDetailView: tabs Übersicht | Logs | Statistik | Terminal | Inspect; RunForm +
                       RunSpecEditor: tabs Allgemein | Ports | Umgebung | Volumes | Netzwerk | Erweitert), ImagesPage (+ ImageDetailView: Übersicht |
                       Schichten | Inspect; PullForm, TagForm, BuildForm, HubSearchView), VolumesPage (+ VolumeDetailView: Übersicht | Inspect;
                       VolumeForm: Allgemein | Optionen | Labels; VolumePruneDialog), NetworksPage (+ NetworkDetailView: Übersicht | Container |
                       Inspect; NetworkForm: Allgemein | Adressen | Labels), StacksPage (+ StackForm: Allgemein | Compose | Umgebung | Container |
                       Ausgabe), TemplatesPage (+ TemplateForm: Vorlage + the tabs of RunSpecEditor), EnginesPage (+ ThixEngineCard, ConnectionForm:
                       Allgemein | Zugang, LocalEngineForm: the quick add as tiles + an own address; an added engine with Speichern … Entfernen), RegistriesPage (+ RegistryForm), SettingsPage (Allgemein | Engine | Container | Cloud | Updates |
                       Erweitert), AboutPage
  Controls/            ListToolbar (search, filter, sort, extras), DataTable (+ TableColumn, TableGroup, Pager – pages count rows, not headings; a
                       group going on over the next page repeats its heading –; cells Text/TwoLines/Badge),
                       PageLayout (List, Form, Header, Tab, buttons, ShowError) + FormFields, ActionBar (one line: buttons lose their words from the right when needed), RowsEditor (+ Editors: KeyValues, Ports, Mounts),
                       StatePill, LogView (AvaloniaEdit), LineChart, TerminalView + TerminalKeys (ThixGate's), SegmentedBar, StatTile, TilePanel,
                       BarChart, ChartPaint, DataColors, ActionBar, IconLabel, InfoBar, FormErrors
  Tray/ Setup/ Dialogs/  TrayIcon (the engine, start/stop the ThixDock engine, running containers, run a container), ThixDockSetup, ConfirmDialog,
                       ProblemReportDialog
  Texts                the German words of the model values
tests/ThixDock.Tests  CoreTests, SyncTests, UiTests, PlatformTests; FakeCloud = MatCloud's general sync in memory
```

## Conventions

- **Microsoft C# coding conventions**, file-scoped namespaces, `_camelCase` fields, human-readable names, early returns, little nesting.
- **Business layer = static classes.** UI never touches DockStore, the Docker client, files, registry or HTTP; validation **and permission
  checks** (AccessGuard, AccessPolicy) live in the business layer. Errors are `BusinessException(message, field)`; forms show them at the
  `MatFormField` whose `FormErrors.Field` is that field (`PageLayout.ShowError` also switches to its tab).
- Every call to an engine goes through `EngineService.UseAsync`; every change first through `AccessGuard.EnsureWritable()` (policy
  ReadOnlyEngines, connections marked "Nur ansehen").
- **Relational rules** (SQLite): PascalCase tables/columns, key `Id` (64 bit), `CreateDate`, `CreateUserId`, `UpdateDate`, `UpdateUserId`,
  `UpdateState` (0 deleted, 1 created, 2 updated); `SyncId` is the GUID in the cloud; tombstones until the cloud has them.
- **Sync rules:** general sync of MatCloud, app `dock`; collections `connections`, `registries`, `templates`, `stacks`; last writer wins by
  UpdatedAt; deletes always leave a tombstone (also while signed out). **No secret goes to the cloud:** registry passwords live in SecretService
  (DPAPI / Keychain) per device and are bound to their server; key files and certificate folders are paths of each device
  (`AppSettings.ConnectionFiles`, never in the synced record). Never log passwords, tokens, environment values or compose files.
- **UI rules:** toolbar above lists (search, filter, sort) – `ListToolbar`; tables with `DataTable` (pagination below when there is more than one
  page); actions below, left-aligned, positive to negative, delete with a gap (`PageLayout.Delete()`); a list page and one create/update page with
  delete; tabs for areas of one item; hide what does not apply (address space of a network driver without one, the fields of another connection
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
- `.github/workflows/desktop.yml`: Windows (test, publish win-x64 single file = `ThixDockSetup.exe`, self test), macOS (test, publish
  osx-arm64 + osx-x64, `package-macos.sh` → dmg/zip), publish (manifest `thixdock-update.json` with `installer`, rolling releases
  `release-channel` / `nightly-channel`, versioned release `v<version>` on main). GitHub Actions must be enabled for the repository
  (Settings › Actions › General) before the first push builds anything.
- MatCloud knows the app id `dock` since contract 1.11.0.
