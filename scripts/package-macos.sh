#!/bin/sh
# Packs a published macOS build into ThixDock.app, a zip (for the update of installed versions) and a disk image
# (for the first installation: drag ThixDock into "Programme").
#
#   scripts/package-macos.sh <publish folder> <rid: osx-arm64|osx-x64> <version> <build number> <output folder>
#
# Runs on macOS (iconutil, codesign, ditto, hdiutil). The app has a window and a menu bar icon; whether it shows in the Dock is not in
# Info.plist: "Anwendung ins Tray minimieren" decides at run time (TrayBehavior – on: in the Dock only while the window is open).
# Without an Apple Developer ID the app is signed ad hoc (needed on Apple Silicon); Gatekeeper then asks once
# (right click > Öffnen, or System Settings > Privacy & Security). Folders chosen for a build or a bind mount may lie in
# Documents, Desktop or Downloads (the usage descriptions say why); engines on the LAN need NSLocalNetworkUsageDescription.
set -eu

publish="$1"
rid="$2"
version="$3"
build="$4"
out="$5"

root="$(cd "$(dirname "$0")/.." && pwd)"
arch="${rid#osx-}"
major=$(sed -n 's:.*<ThixDockMajor>\(.*\)</ThixDockMajor>.*:\1:p' "$root/Directory.Build.props")
minor=$(sed -n 's:.*<ThixDockMinor>\(.*\)</ThixDockMinor>.*:\1:p' "$root/Directory.Build.props")
work="$(mktemp -d)"
app="$work/ThixDock.app"

mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources" "$out"
cp -R "$publish/." "$app/Contents/MacOS/"
chmod +x "$app/Contents/MacOS/ThixDock"

# App icon from the rendered branding (tools/render-icons.js): the macOS variant keeps Apple's margin around the tile.
iconset="$work/ThixDock.iconset"
mkdir -p "$iconset"
for size in 16 32 128 256 512; do
  cp "$root/branding/png/thixdock-mac-${size}.png" "$iconset/icon_${size}x${size}.png"
  double=$((size * 2))
  cp "$root/branding/png/thixdock-mac-${double}.png" "$iconset/icon_${size}x${size}@2x.png"
done
iconutil -c icns "$iconset" -o "$app/Contents/Resources/ThixDock.icns"

cat > "$app/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleIdentifier</key>
  <string>info.schmoldt.thixdock</string>
  <key>CFBundleName</key>
  <string>ThixDock</string>
  <key>CFBundleDisplayName</key>
  <string>ThixDock</string>
  <key>CFBundleExecutable</key>
  <string>ThixDock</string>
  <key>CFBundleIconFile</key>
  <string>ThixDock</string>
  <key>CFBundlePackageType</key>
  <string>APPL</string>
  <key>CFBundleShortVersionString</key>
  <string>${major}.${minor}.${build}</string>
  <key>CFBundleVersion</key>
  <string>${build}</string>
  <key>CFBundleGetInfoString</key>
  <string>ThixDock ${version}</string>
  <key>NSHumanReadableCopyright</key>
  <string>© Matthias Schmoldt</string>
  <key>LSMinimumSystemVersion</key>
  <string>13.0</string>
  <key>LSApplicationCategoryType</key>
  <string>public.app-category.developer-tools</string>
  <key>NSHighResolutionCapable</key>
  <true/>
  <key>CFBundleDevelopmentRegion</key>
  <string>de</string>
  <key>NSLocalNetworkUsageDescription</key>
  <string>ThixDock verbindet sich mit Docker-Engines in deinem Netzwerk (Server, NAS) und öffnet die Ports deiner Container.</string>
  <key>NSDocumentsFolderUsageDescription</key>
  <string>ThixDock liest Ordner, die du zum Bauen eines Images oder als Volume eines Containers wählst – auch in „Dokumente“.</string>
  <key>NSDesktopFolderUsageDescription</key>
  <string>ThixDock liest Ordner, die du zum Bauen eines Images oder als Volume eines Containers wählst – auch auf dem Schreibtisch.</string>
  <key>NSDownloadsFolderUsageDescription</key>
  <string>ThixDock liest Ordner, die du zum Bauen eines Images oder als Volume eines Containers wählst – auch in „Downloads“.</string>
</dict>
</plist>
PLIST

# A UUID of its own, before signing: with the one of every .NET program macOS takes the app for another one and never asks for "Lokales Netzwerk" (Apple TN3179).
perl "$root/scripts/macho-uuid.pl" "$app/Contents/MacOS/ThixDock" "info.schmoldt.thixdock/$rid"

# Ad-hoc signature: Apple Silicon runs only signed code. A Developer ID signature + notarization can replace it later.
codesign --force --deep --sign - "$app"
codesign --verify --deep --strict "$app"

# Update package (MacAppBundle unpacks it with ditto) and disk image for the first installation.
ditto -c -k --keepParent "$app" "$out/ThixDock-macOS-${arch}.zip"

dmg_root="$work/dmg"
mkdir -p "$dmg_root"
cp -R "$app" "$dmg_root/"
ln -s /Applications "$dmg_root/Programme"
hdiutil create -volname "ThixDock" -srcfolder "$dmg_root" -ov -format UDZO "$out/ThixDock-macOS-${arch}.dmg" >/dev/null

rm -rf "$work"
ls -l "$out"
