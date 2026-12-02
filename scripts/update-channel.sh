#!/usr/bin/env bash
# The decisions of the CI step "Publish to the update channel" (.github/workflows/desktop.yml), kept here so the tests can run them.
# Only text in, text out: it never calls gh, never deletes anything itself. POSIX tools only (GNU and BSD alike).
#
#   update-channel.sh published-build <manifest>
#       The buildNumber of the manifest the channel release holds now (0 when there is none or it cannot be read). A run whose build is
#       lower must not publish: a re-run of an older run would otherwise put the channel back to an older build.
#
#   update-channel.sh cleanup <manifest> <id>      (the asset names of the release on standard input)
#       The own-name packages (<name>-<build>.<attempt>.<ext>) that may go, one per line. <manifest> is the manifest read back from the
#       release AFTER it was uploaded. Kept: every file that manifest names, the packages of this build (<id>) and of the newest other
#       build (a client may still hold its manifest). Without a readable manifest that names files nothing goes.
set -eu

pattern='^(ThixDockSetup|ThixDock-macOS-arm64|ThixDock-macOS-x64)-([0-9]+\.[0-9]+)\.(exe|zip|dmg)$'

published_build() {
  manifest="$1"
  build=""
  if [ -f "$manifest" ]; then
    build=$(sed -nE 's/^[[:space:]]*"buildNumber"[[:space:]]*:[[:space:]]*([0-9]+).*/\1/p' "$manifest" | head -n 1)
  fi
  printf '%s\n' "${build:-0}"
}

cleanup() {
  manifest="$1"
  id="$2"
  names=$(cat)
  [ -f "$manifest" ] || exit 0
  named=$(grep -oE '"(setup|file)"[[:space:]]*:[[:space:]]*"[^"]+"' "$manifest" | sed -E 's/.*"([^"]+)"$/\1/' || true)
  [ -n "$named" ] || exit 0

  ids=$(printf '%s\n' "$names" | sed -nE "s/${pattern}/\2/p" | sort -t. -k1,1n -k2,2n -u)
  keep=$( { printf '%s\n' "$id"; printf '%s\n' "$named" | sed -nE "s/${pattern}/\2/p"; printf '%s\n' "$ids" | grep -vxF "$id" | tail -n 1; } || true)

  printf '%s\n' "$names" | while IFS= read -r name; do
    build=$(printf '%s\n' "$name" | sed -nE "s/${pattern}/\2/p")
    [ -n "$build" ] || continue
    printf '%s\n' "$named" | grep -qxF "$name" && continue
    printf '%s\n' "$keep" | grep -qxF "$build" && continue
    printf '%s\n' "$name"
  done
}

case "${1:-}" in
  published-build) published_build "$2" ;;
  cleanup) cleanup "$2" "$3" ;;
  *) echo "usage: update-channel.sh published-build <manifest> | cleanup <manifest> <id>" >&2; exit 2 ;;
esac
