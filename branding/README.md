# ThixDock – Logo

Drei Schiffscontainer an einer Kaimauer am Wasser, der obere hängt noch am Haken eines Krans: ein Hafen, der Container annimmt und
verschickt. Petrolfarbene Kachel, weiße Container und einer in Bernstein.

| Farbe | Wert | Einsatz |
|---|---|---|
| Akzent | **#0E7490** | App-Akzent, weißer Text darauf 5,4 : 1 |
| Kachel-Verlauf | **#2FC4D8 → #0E7490** | Kachel |
| Kai / Kran | **#0B3442** | Kaimauer, Seil und Haken |
| Bernstein | **#FFC857** (Rippen #C98A12) | der gehobene Container |
| Container | **#FFFFFF → #E3F6F9** (Rippen #8CCFDB) | die Container am Kai |

| Datei | Detailstufe | Einsatz |
|---|---|---|
| `logo-icon.svg` | voll (ab 48 px): Kran mit Haken, Container mit Rippen, Kai, Wellen | App-Icon (Windows-.ico ab 48 px, macOS-.icns), Fenster, Über-Seite |
| `logo-small.svg` | reduziert (16–32 px): drei glatte Container und der Kai, Kachel randlos | Favicon, kleine .ico-Größen, Taskleiste |
| `logo-tray.svg` | einfarbig, ohne Kachel: drei Container auf dem Kai | macOS-Menüleiste (Template-Bild, das System färbt es) |
| `logo-cloud.svg` | voll, randlose Kachel mit Wolke | Kachel für Startbildschirme und die MatCloud (auch „maskable“): `png/thixdock-cloud-*.png` |
| `logo-full.svg` | Icon und Wortmarke „Thix**Dock**“ | README, Kopfzeilen, Über-Seiten |

`png/` enthält alle gerenderten Größen. Nach jeder Änderung an einer SVG neu erzeugen:

```
cd tools && npm install && node render-icons.js
```

Das Skript rendert mit Playwrights Headless-Shell (nie Edge oder Chrome unter Windows) und schreibt zusätzlich `src/ThixDock/Assets/*`: `thixdock.ico`, die
Tray-Icons und die Logos. Die macOS-Varianten `png/thixdock-mac-*.png` lassen den Rand frei, den Apple um die Kachel verlangt;
`scripts/package-macos.sh` baut daraus das `.icns`. Das Logo liegt außerdem in der MatCloud unter `src/MatCloud/wwwroot/img/apps/thixdock*`.
