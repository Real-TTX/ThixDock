<p align="center"><img src="branding/png/thixdock-full.png" alt="ThixDock" width="420"></p>

# ThixDock

Die Oberfläche für Docker – eine Alternative zu Docker Desktop, für Windows, macOS und Linux (C#, Avalonia mit MatDesktop). Es bietet:

- **Container** auf einen Blick, nach Compose-Stack gruppiert, mit CPU und Speicher: starten, stoppen, neu starten, pausieren, beenden erzwingen, löschen
- **Logs** live und in Farbe (auch eines ganzen Stacks), **Statistiken** der letzten Minute, ein **Terminal** und die **Dateien** im Container
- **Images** ziehen (mit Fortschritt), taggen, hochladen, im Docker Hub suchen und aus einem Ordner bauen (mit Argumenten, Stufe und Plattform)
- **Volumes** mit ihren Daten (ansehen, exportieren, importieren, klonen, leeren), **Netzwerke** und **Stacks** (Compose-Projekte)
- **Vorlagen** für Container, die du immer wieder startest
- eine **eigene Engine**: unter Windows eine WSL-2-Distribution, unter macOS eine virtuelle Maschine (Colima) – ohne Docker Desktop; dazu `docker`, `docker compose` und `docker buildx` fürs Terminal
- jede Engine dieses Computers (Docker Desktop, Colima, OrbStack, Podman …), **Server über SSH oder TLS** und die **Umgebungen eines MatDock**
- **Registries** (Docker Hub, GitHub, eigene) mit Konto

Mit der MatCloud sind Verbindungen, Registries, Vorlagen und Stacks auf jedem PC und Mac gleich.

![Die Container der Engine, nach Stack gruppiert, mit Status und Ports](docs/images/main-containers-light.png)

## Screenshots

| Übersicht | Ein Container |
|---|---|
| ![Engine, Kacheln, Speicherplatz und die letzten Ereignisse](docs/images/main-overview-light.png) | ![Name, Image, Ports, Netzwerke, Volumes und Variablen](docs/images/main-container-light.png) |

| Logs | Statistik |
|---|---|
| ![Das Log live, Fehlerausgabe rot](docs/images/main-logs-light.png) | ![CPU, Speicher, Netzwerk und Festplatte der letzten Minute](docs/images/main-stats-light.png) |

| Dateien im Container | Logs eines Stacks |
|---|---|
| ![Die Dateien eines Containers, geänderte markiert](docs/images/main-files-light.png) | ![Die Logs aller Container des Stacks, jeder Dienst in seiner Farbe](docs/images/main-stack-logs-dark.png) |

| Daten eines Volumes | Image bauen |
|---|---|
| ![Die Dateien im Volume, Export, Import, Klonen und Leeren](docs/images/main-volume-data-light.png) | ![Dockerfile, Stufe, Plattform und Argumente](docs/images/main-build-light.png) |

| Terminal | Container ausführen |
|---|---|
| ![Eine Shell im Container](docs/images/main-terminal-dark.png) | ![Image, Name, Ports, Umgebung, Volumes, Netzwerk](docs/images/main-run-light.png) |

| Images | Schichten eines Images |
|---|---|
| ![Die Images mit Größe und Verwendung](docs/images/main-images-light.png) | ![Die Schichten von postgres:16-alpine](docs/images/main-image-layers-light.png) |

| Engines | Eine Verbindung |
|---|---|
| ![ThixDock-Engine, die Engines dieses Computers und Verbindungen](docs/images/main-engines-light.png) | ![Eine SSH-Verbindung zu einem Server](docs/images/main-connection-light.png) |

| Lokale Engine hinzufügen | Eine Umgebung von MatDock |
|---|---|
| ![Docker Desktop und Podman mit einem Klick hinzufügen](docs/images/main-local-engine-light.png) | ![Im Browser bei MatDock anmelden und die Umgebung wählen](docs/images/main-connection-matdock-light.png) |

| Stacks | Ein Netzwerk |
|---|---|
| ![Compose-Stacks: gespeichert und in der Engine](docs/images/main-stacks-light.png) | ![Die Container im Netzwerk shop_default](docs/images/main-network-dark.png) |

Alle Bilder in [`docs/images`](docs/images) gibt es hell und dunkel. Sie entstehen mit `ThixDock --snapshot` gegen die Demo-Engine (die Stacks „shop“ und „monitoring“).

## Was ThixDock kann

### Engines

- **Die ThixDock-Engine.** Windows: ThixDock legt eine WSL-2-Distribution „ThixDock“ aus dem Mini-Root-Dateisystem von Alpine Linux an (wenige MB, die Prüfsumme wird mit der von Alpine verglichen) und installiert darin docker und docker compose. dockerd läuft, solange ThixDock läuft. Zusätzlich antwortet die Engine unter `\\.\pipe\docker_engine` – `docker ps` im Terminal erreicht sie, solange Docker Desktop nicht läuft. Ordner von Windows gehen in Bind-Mounts wie bei Docker Desktop: `docker run -v C:\src:/app …`, Binds in Compose-Dateien und die Ordner-Zeilen im Formular „Container ausführen“ (ThixDock übersetzt sie nach `/mnt/c/…`; Freigaben wie `\\server\freigabe` nicht). Die Konfiguration von dockerd (`daemon.json`: Registry-Spiegel, unsichere Registries, DNS, Log-Optionen) lässt sich unter Einstellungen › Engine bearbeiten; dockerd prüft sie, dann startet die Engine neu. Fehlt WSL, installiert ThixDock es (mit Administratorrechten, danach ein Neustart). macOS: eine Colima-Maschine „thixdock“ (Colima, docker und docker compose kommen aus Homebrew); CPUs, Arbeitsspeicher und Speicherplatz stehen in den Einstellungen.
- **Die Engines dieses Computers** findet ThixDock selbst: Docker Desktop, einen Docker-Dienst, Colima, OrbStack, Rancher Desktop, Podman und `DOCKER_HOST`. Docker Desktop erscheint in der Engine-Auswahl oben als „Docker Desktop“ (unter Windows über seine eigene Pipe `dockerDesktopLinuxEngine`, wie Dockers Kontext „desktop-linux“) – auch dann, wenn die ThixDock-Engine schon `docker_engine` bedient; die ThixDock-Engine steht nie ein zweites Mal als „Docker-Engine“ in der Liste.
- **Lokale Engine hinzufügen** (Schnellstart wie „Add environment“): die Seite zeigt die Engines dieses Computers als Kacheln – Docker Desktop, Podman, Colima, OrbStack, Rancher Desktop, ein Docker-Dienst; Docker Desktop auch dann, wenn es installiert ist, aber gerade nicht läuft. Ein Klick auf „Hinzufügen“ nimmt sie in die Liste, und ThixDock zeigt sie gleich. Darunter lässt sich eine eigene Adresse eintragen (Windows: eine Named Pipe, macOS: ein Socket) und testen. Eine hinzugefügte Engine bleibt unter ihrem Namen in der Liste, auch wenn sie gerade nicht läuft („Gerade nicht gefunden“), und lässt sich ändern und entfernen (die Engine selbst bleibt). Sie gilt nur auf diesem Gerät und geht nicht in die Cloud; die Richtlinie `LockConfiguration` sperrt das Hinzufügen. Auch im Engine-Menü oben: „Lokale Engine hinzufügen …“.
- **docker-Programme fürs Terminal** (Einstellungen › Engine › docker-Programm): ThixDock zeigt, ob `docker`, `docker compose` und `docker buildx` da sind, und richtet sie ohne Administratorrechte ein – Windows: von download.docker.com und den GitHub-Releases, jede Datei mit SHA-256 geprüft, `docker.exe` in `%LocalAppData%\Programs\ThixDock\bin` (im PATH), die Plugins in `%UserProfile%\.docker\cli-plugins`; macOS: aus Homebrew, mit `cliPluginsExtraDirs` in `~/.docker/config.json`. Die Deinstallation entfernt sie wieder.
- **Verbindungen zu anderen Computern:** über **SSH** (der Server braucht nur docker; Anmeldung mit Schlüssel oder SSH-Agent, ein neuer Rechner wird beim ersten Mal gemerkt, ein geänderter Schlüssel abgelehnt), über **TCP** oder **TCP mit TLS** (ca.pem, cert.pem, key.pem). Eine Verbindung kann „Nur ansehen“ sein: Dann ändert ThixDock dort nichts.
- **Umgebungen eines MatDock** (Art „MatDock“ einer Verbindung): Adresse von MatDock eintragen, „Im Browser anmelden“ – MatDock zeigt denselben Code wie ThixDock, dort „Allow“ wählen –, dann die Umgebung wählen. Wie bei ThixPaper mit MatPaper bekommt der Computer einen eigenen Schlüssel, der verschlüsselt auf dem Gerät bleibt (nie in der Cloud); in MatDock unter Profile › Apps lässt er sich wieder trennen, und die letzte Verbindung eines Geräts zu einem MatDock trennt ihn beim Löschen selbst. MatDock erreicht den Host der Umgebung (SSH oder Socket) und reicht die Docker-API durch (`docker system dial-stdio` hinter einem WebSocket): Container, Logs, Statistik, Terminal, Dateien, Images, Volumes und Netzwerke gehen wie bei jeder Engine. Verbinden dürfen nur Administratoren von MatDock (der Zugang ist so mächtig wie das Terminal von MatDock). Stacks bringt auf einer Umgebung von MatDock MatDock selbst hoch; ThixDock startet, stoppt und entfernt sie dort.
- Die gewählte Engine steht oben in der Titelleiste, mit Zustand und Version. Ein Klick wechselt sie.

### Container

- Liste mit Suche, Filter (laufend, gestoppt, mit Fehler) und Sortierung, nach Stack gruppiert; Container ohne Stack stehen unter „Einzelne Container“. Ein gewählter Stack gilt für alle seine Container. CPU und Speicher jedes laufenden Containers stehen in der Liste, die Summe neben der Anzahl (im Hintergrund gemessen, höchstens vier Abfragen zugleich).
- Ports als Links: `8080:80` öffnet `http://localhost:8080`. Volumes in der Übersicht führen zu ihrer Seite, Ordner dieses Computers öffnen sich im Explorer bzw. Finder.
- Details mit den Reitern Übersicht, Logs (live, mit Zeiten, Suche, ANSI-Farben), Statistik, Terminal, **Dateien** und Inspect. Umbenennen, duplizieren, als Vorlage speichern, beenden erzwingen; beim Löschen auf Wunsch mit seinen anonymen Volumes.
- **Dateien:** Ordner des laufenden Containers durchsuchen (seit dem Start geänderte und neue Dateien sind markiert), Dateien und Ordner herunterladen, Dateien hochladen, löschen, Textdateien ansehen. Images ohne Shell (distroless) liest ThixDock über das Archiv.
- **Container ausführen:** Image (wird gezogen, wenn es fehlt), Name, Befehl, Neustart, Ports, Umgebung, Volumes und Ordner, Netzwerk, Einstiegspunkt, Benutzer, Grenzen für Speicher und CPU, Labels. Fehler stehen direkt am Feld.
- Endet ein Container mit einem Fehler, den niemand ausgelöst hat, meldet ThixDock das.

### Images, Volumes, Netzwerke, Stacks

- Images ziehen, hochladen (mit dem passenden Registry-Konto), taggen, löschen, im Docker Hub suchen (mit Filter „Nur offizielle“ und Sortierung), aus einem Ordner mit Dockerfile bauen (`.dockerignore` gilt): Build-Argumente, Ziel-Stufe (aus den `FROM … AS` des Dockerfiles), Plattform (linux/amd64, linux/arm64), Labels, Basis-Images neu ziehen, ohne Cache. Es baut der klassische Builder der Engine; nutzt das Dockerfile etwas, das nur BuildKit kann (`RUN --mount`, Heredocs, `# syntax=`), sagt ThixDock das vorher.
- Volumes und Netzwerke: eine Seite je Volume bzw. Netzwerk – „Neu“ legt an, danach zeigt dieselbe Seite es (wer nutzt es?) mit „Löschen“ (nicht bei Dockers eigenen Netzwerken). Ein Netzwerk fragt nur nach dem, was sein Treiber kennt.
- **Daten eines Volumes:** die Dateien ansehen und herunterladen, das Volume als `.tar.gz` exportieren, ein Archiv importieren, es klonen (ein neues Volume mit einer Kopie) oder leeren. Dafür nutzt ThixDock einen kurzlebigen Hilfscontainer (busybox), der in keiner Liste erscheint und immer wieder verschwindet.
- Stacks: Compose-Datei und `.env` liegen in ThixDock (und in der Cloud). „Bereitstellen“ ruft `docker compose up` dort auf, wo die Engine läuft. Jeder Compose-Stack der Engine lässt sich starten, stoppen und herunterfahren; der Reiter **Logs** zeigt die Logs aller seiner Container nach Zeit zusammengeführt, jeden Dienst in seiner Farbe.
- Aufräumen: gestoppte Container, ungenutzte Images, Netzwerke, Build-Cache und – nur wenn du es willst – Volumes.

## Installation

Fertige Builds liegen unter [Releases](https://github.com/Real-TTX/ThixDock/releases):

- **Windows:** `ThixDockSetup.exe` installiert ThixDock ohne Administratorrechte für dein Benutzerkonto nach `%LocalAppData%\Programs\ThixDock`. Die Exe ist zugleich ihr eigenes Setup: Starten installiert oder aktualisiert, „Installierte Apps“ deinstalliert.
- **macOS:** `ThixDock-macOS-arm64.dmg` (Apple Silicon) oder `ThixDock-macOS-x64.dmg` (Intel) öffnen und ThixDock in „Programme“ ziehen. Beim ersten Start in „Programme“ gelten die Standardoptionen des Setups (kein Autostart, automatische Updates, ins Tray minimieren); wird ThixDock gelöscht, entfernt sich sein Anmeldeobjekt beim nächsten Anmelden selbst.
- **Linux** (x64): `ThixDock-linux-x64.tar.gz` entpacken und `./install.sh` starten – ohne Root-Rechte; `./install.sh --remove` entfernt es wieder. Ohne eigene Engine: ThixDock nimmt den Docker-Dienst des Systems, Docker ohne Root-Rechte, Docker Desktop, Podman oder eine Verbindung zu einem anderen Computer.

Das Setup bietet einen Autostart bei der Anmeldung an (aus als Standard). ThixDock startet dann unsichtbar im Infobereich beziehungsweise in der Menüleiste und mit ihm die ThixDock-Engine.

**Anwendung ins Tray minimieren** (Einstellungen › Allgemein, auch beim Installieren gefragt, an als Standard): an – das Fenster zu schließen versteckt es nur, ThixDock läuft mit dem Zustand der Engine und den laufenden Containern im Infobereich / in der Menüleiste weiter; auf dem Mac steht ThixDock nur bei offenem Fenster im Dock. Aus – kein Symbol im Infobereich, Schließen beendet ThixDock, auf dem Mac ein normales Programm im Dock. Ganz beenden geht immer über „Beenden“ – das stoppt auch die ThixDock-Engine (abschaltbar).

Tray-Standard (entschieden 13.12.2026): ins Tray minimieren an, Autostart aus (gilt für Neuinstallationen; fehlt der Wert in einer bestehenden Installation, gilt der Standard „an“, ein eingerichteter Autostart bleibt).

Ohne Fenster (für Skripte, Intune und Ähnliches):

| Befehl | Wirkung |
|---|---|
| `ThixDockSetup.exe --quiet` | installiert mit den Standardoptionen |
| `ThixDockSetup.exe --update` | installiert oder aktualisiert still |
| `ThixDock.exe --uninstall [--quiet]` | deinstalliert; deine Daten und die ThixDock-Engine bleiben, wenn du nichts anderes wählst |

### Updates

Jeder Kanal hat ein mitlaufendes Release: `release-channel` für den Branch `main` und `nightly-channel` für `dev`. Darin liegt `thixdock-update.json` mit Version, Build-Nummer und SHA-256 jedes Pakets.

ThixDock prüft kurz nach dem Start und danach alle 6 Stunden. Es lädt eine neue Version im Hintergrund und prüft die Prüfsumme.

Mit „Updates automatisch installieren“ (Full-Auto-Update, Standard) installiert ThixDock ohne Rückfrage – aber nie, während du das Fenster benutzt: Wurde es in den letzten zehn Minuten benutzt, wartet das Update. Das geht nur zusammen mit „Automatisch nach Updates suchen“. Schlägt eine Installation fehl, versucht ThixDock denselben Build erst nach 12 Stunden oder mit einem neueren wieder. Unter Einstellungen › Updates geht es auch von Hand. Lokale Builds aktualisieren sich nie selbst. Deine Container laufen beim Update weiter.

Das Update-Manifest kommt in jedem Kanal als Letztes: Es zeigt nur auf Pakete, die schon hochgeladen sind.

Administratoren können per Richtlinie eingreifen. Unter Windows liegt sie in `HKLM\SOFTWARE\Policies\ThixDock` (DWORD 1), unter macOS im Konfigurationsprofil `info.schmoldt.thixdock`:

- `LockConfiguration` sperrt die Einstellungen.
- `DisableCloud` schaltet die Synchronisierung ab.
- `DisableUpdates` schaltet die Updates ab.
- `ReadOnlyEngines` lässt ThixDock nur anzeigen: nichts wird gestartet, gestoppt, angelegt oder gelöscht.
- `DisableRemoteEngines` erlaubt nur die Engines dieses Computers.
- `DisableEngineSetup` überlässt die ThixDock-Engine dem Administrator.

## Sync mit der MatCloud

Die MatCloud ist die selbst betriebene Cloud der Thix-Apps. ThixDock nutzt ihre allgemeine Synchronisierung (App `dock`).

**Verbinden:** Einstellungen › Cloud – die Adresse eintragen und im Browser anmelden (ThixDock zeigt einen Code, du bestätigst ihn auf der Seite der Cloud) oder mit Benutzername und Passwort. Das Passwort wird nie gespeichert, nur ein Geräte-Token (DPAPI unter Windows, Schlüsselbund unter macOS). Installiert MatLauncher ThixDock, übernimmt ThixDock dessen Anmeldung.

**Was abgeglichen wird:** Verbindungen, Registry-Konten, Vorlagen und Stacks. Die zuletzt gemachte Änderung gewinnt, Gelöschtes verschwindet überall. **Passwörter und Zugriffstoken der Registries verlassen das Gerät nie** – auf einem anderen Computer fragt das Konto einmal danach. Schlüssel- und Zertifikatsdateien sind Pfade des jeweiligen Geräts. Bei MatDock meldet sich jedes Gerät selbst an.

## Aufbau

| Projekt | Inhalt |
|---|---|
| `src/ThixDock.Core` | Modelle, Business-Layer (statische Klassen: `EngineService`, `ThixEngineService`, `ContainerService`, `ImageService`, `VolumeService`, `NetworkService`, `StackService`, `TemplateService`, `ConnectionService`, `RegistryService`, `AccessGuard`, `SyncService` …), Infrastruktur (der eigene Docker-Client über Named Pipe, Unix-Socket, TCP/TLS, SSH, WSL und den Tunnel von MatDock; `DemoEngine`; `DockStore` mit SQLite …) |
| `src/ThixDock.Core/MatCloud` | Kopie des Vertrags von MatCloud. Wird hier nie bearbeitet. |
| `src/ThixDock` | Avalonia-App mit MatDesktop und AvaloniaEdit: Hauptfenster, Seiten, Tabellen, Formulare, Terminal, Dialoge, Setup, Tray, Selbsttest, Snapshots |
| `src/ThixDock/MatDesktop` | Kopie des Desktop-Toolkits aus MatDesign. Wird hier nie bearbeitet. |
| `tests/ThixDock.Tests` | Business-Layer und Oberfläche gegen die Demo-Engine, Sync zweier Computer, Setup und Updates |
| `branding/`, `tools/` | Logo in allen Detailstufen und das Skript, das daraus PNG, ICO und ICNS macht |

## Bauen

```bash
dotnet build ThixDock.slnx
dotnet test tests/ThixDock.Tests
dotnet run --project src/ThixDock
```

- Eine eigene Instanz mit eigenen Daten bekommst du mit `THIXDOCK_DATA_DIR=<ordner>`, die Demo-Engine in der Liste mit `THIXDOCK_DEMO=1`.
- Windows-Build wie in der CI: `dotnet publish src/ThixDock -c Release -r win-x64 -o publish`. Danach prüft sich das Programm mit `publish\ThixDock.exe --self-test bericht.txt` selbst.
- Die Bilder für README und Doku: `dotnet run --project src/ThixDock -- --snapshot docs/images`.

## Versionierung

| Kanal | Branch | Format | Beispiel |
|---|---|---|---|
| Release | `main` | `<major>.<minor>.<build>-<builddate>` | `0.1.42-20261201` |
| Nightly | `dev` | `nightly-<build>-<builddate>` | `nightly-42-20261201` |
| Local | alles andere | `local-<builddate>` | `local-20261201` |

Jeder Push baut – auf `main` und `dev` für die Kanäle, auf allen anderen Branches als `local`-Build, dessen Pakete nur als Artefakte der Action liegen (nie in einem Kanal).

`major.minor` steht in `Directory.Build.props`. Die Build-Nummer ist die Laufnummer der GitHub-Action `desktop`. Der Update-Check vergleicht sie.

## Hinweise

- macOS: Das DMG ist nur ad-hoc signiert, denn es gibt kein Apple-Developer-Konto. Beim ersten Start mit Rechtsklick auf die App „Öffnen“ wählen.
- Windows: Setup und Exe sind nicht signiert. SmartScreen kann beim ersten Start nachfragen.
- Kubernetes und Docker-Extensions bietet ThixDock (noch) nicht.
