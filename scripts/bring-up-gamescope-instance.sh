#!/bin/bash
# Bring up a PRIVATE gamescope compositor and one ISOLATED STS2 instance inside it, for live checks that need
# a rendering game. Nothing here touches the operator's desktop or their game.
#
# WHY GAMESCOPE AND NOT XVFB. Xvfb makes an awaited engine frame many times slower than on a real display, and
# work that awaits different numbers of engine frames is distorted by different amounts, so timings taken under
# Xvfb do not compare. `gamescope --backend headless` gives a headed X11/Vulkan game on the real GPU with no
# window on anybody's screen: gamescope logs `vulkan: selecting physical device '<GPU>'` and starts its own
# XWayland (the child sees DISPLAY=:N, WAYLAND_DISPLAY empty, GAMESCOPE_WAYLAND_DISPLAY=gamescope-0).
#
# Direct Wayland into that compositor STALLED when it was tried (project memory, phase-7 round), so the game is
# launched with --display-driver x11 against gamescope's XWayland. That is a deliberate choice, not an oversight.
#
# WHAT IT COSTS, and why a caller is told: the compositor plus the game take seconds to become useful and about
# a gigabyte of RSS. That is startup, not the cost of whatever runs next. This script measures it and writes it to
# a record a caller can fold into its own overhead accounting, so it is seen to be excluded rather than assumed.
#
#   scripts/bring-up-gamescope-instance.sh --instance <name> \
#     --cache-root ~/.cache/couchcoop/<name>-cache --record ~/.cache/couchcoop/<name>-bringup.json
#
# The run dir (scratch config, instance, logs) is $XDG_STATE_HOME/couchcoop/bringup/gamescope/<name>, not /tmp:
# /tmp shares the root filesystem here, and a few hundred MB per instance name filled it.
#
# Then, and only then, drive the game and run the check. Teardown:
#   scripts/bring-up-gamescope-instance.sh --instance <name> --teardown
# which also removes the instance's copied profile and caches (scripts/lib/trim-instance.mjs) unless --keep-profile.
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
INSTANCE=""
CACHE_ROOT=""
RECORD=""
WIDTH=1920
HEIGHT=1080
TEARDOWN=0
PLAN_ONLY=0
LOCK_HELD=0
KEEP_PROFILE=0

die() { echo "bring-up: $*" >&2; exit 1; }

while [ $# -gt 0 ]; do
  case "$1" in
    --instance) INSTANCE="$2"; shift 2 ;;
    --cache-root) CACHE_ROOT="$2"; shift 2 ;;
    --record) RECORD="$2"; shift 2 ;;
    --width) WIDTH="$2"; shift 2 ;;
    --height) HEIGHT="$2"; shift 2 ;;
    --teardown) TEARDOWN=1; shift ;;
    --keep-profile) KEEP_PROFILE=1; shift ;;
    --plan) PLAN_ONLY=1; shift ;;
    --i-hold-the-live-lock) LOCK_HELD=1; shift ;;
    -h|--help) sed -n '2,33p' "${BASH_SOURCE[0]}"; exit 0 ;;
    *) die "unknown argument $1" ;;
  esac
done

[ -n "$INSTANCE" ] || die "--instance <name> is required"
RUN_DIR="${XDG_STATE_HOME:-$HOME/.local/state}/couchcoop/bringup/gamescope/$INSTANCE"
CONFIG="$RUN_DIR/sts2.$INSTANCE.yaml"
GS_LOG="$RUN_DIR/gamescope.log"
GS_PIDFILE="$RUN_DIR/gamescope.pid"
GS_STARTFILE="$RUN_DIR/gamescope.start-ticks"

proc_start_ticks() {
  awk '{print $22}' "/proc/$1/stat" 2>/dev/null
}

gamescope_is_ours() {
  local pid="$1"
  local expected_start_ticks="${2:-}"
  [ -d "/proc/$pid" ] || return 1
  tr '\0' ' ' < "/proc/$pid/cmdline" | grep -q gamescope || return 1
  [ -z "$expected_start_ticks" ] || [ "$(proc_start_ticks "$pid")" = "$expected_start_ticks" ]
}

require_live_gamescope() {
  local expected_start_ticks="$1"
  if ! gamescope_is_ours "$GS_PID" "$expected_start_ticks"; then
    echo "--- gamescope log ---" >&2
    tail -80 "$GS_LOG" >&2 || true
    die "gamescope exited or was replaced during instance launch"
  fi
}

# ---------------------------------------------------------------------------------------------------------
# Teardown
# ---------------------------------------------------------------------------------------------------------
if [ "$TEARDOWN" = "1" ]; then
  if [ -f "$CONFIG" ]; then
    sts2 --config "$CONFIG" --instance "$INSTANCE" game close >/dev/null 2>&1 || true
  fi
  if [ -f "$GS_PIDFILE" ]; then
    GS_PID="$(cat "$GS_PIDFILE")"
    GS_START_TICKS="$(cat "$GS_STARTFILE" 2>/dev/null || true)"
    # Only ever OUR compositor: the pid file is written by this script and the process is checked to still be
    # gamescope with its original process identity before it is signalled. Never a pkill pattern — see the
    # pkill-headless-self-match memory.
    if gamescope_is_ours "$GS_PID" "$GS_START_TICKS"; then
      kill "$GS_PID" 2>/dev/null || true
      for _ in $(seq 1 100); do
        gamescope_is_ours "$GS_PID" "$GS_START_TICKS" || break
        sleep 0.1
      done
      gamescope_is_ours "$GS_PID" "$GS_START_TICKS" \
        && die "gamescope PID $GS_PID survived teardown"
    fi
    rm -f "$GS_PIDFILE" "$GS_STARTFILE"
  fi
  # A finished instance keeps its logs and recordings, not its copied profile and caches.
  if [ "$KEEP_PROFILE" != "1" ] && [ -d "$RUN_DIR/instances/$INSTANCE/user/SlayTheSpire2" ]; then
    node "$REPO_ROOT/scripts/lib/trim-instance.mjs" "$RUN_DIR/instances/$INSTANCE/user" || echo "bring-up: the instance's profile was left in place" >&2
  fi
  echo "bring-up: torn down $INSTANCE"
  exit 0
fi

# ---------------------------------------------------------------------------------------------------------
# Refusals BEFORE anything is started
# ---------------------------------------------------------------------------------------------------------
[ -n "$CACHE_ROOT" ] || die "--cache-root is required: the bench purges it, so it must be private to this instance"
case "$(readlink -f "$CACHE_ROOT")" in
  "$HOME"/.local/share/SlayTheSpire2*|"$HOME"/.steam*)
    die "--cache-root $CACHE_ROOT is inside the operator's own game data" ;;
esac

# The lease protects the GAME, so it is required exactly when a game is about to start. --plan brings up only a
# private compositor with a `sleep` inside it, which touches nothing anybody else owns.
if [ "$LOCK_HELD" != "1" ] && [ "$PLAN_ONLY" != "1" ]; then
  cat >&2 <<'MSG'
bring-up: this starts a real game process. Take the live-QA lease first (the `couch-live-lock` skill), then
re-run with --i-hold-the-live-lock. The operator's own game is never a lock holder and is never driven or
stopped by anything here; this script only ever touches the instance it launches.
MSG
  exit 2
fi

command -v gamescope >/dev/null || die "gamescope is not installed; there is no valid display for a cross-lane timing verdict on this box"
command -v sts2 >/dev/null || die "the sts2 CLI is not on PATH"

mkdir -p "$RUN_DIR" "$CACHE_ROOT"

# ---------------------------------------------------------------------------------------------------------
# A SCRATCH config, because the repo's sts2.local.yaml fights this
# ---------------------------------------------------------------------------------------------------------
# sts2.local.yaml is cwd-discovered and injects its own launchWrapper plus `--display-driver wayland`. Running
# from the repo root with that file present would put the game on the operator's compositor. So the config this
# script uses is generated here, carries only what this run needs, and is passed explicitly with --config.
#
# instances.symlinkUserDataDirs is [] deliberately: a named instance otherwise inherits the shared couch-coop
# symlink and clobbers the operator's browser-port record, which is how another agent loses their instance.
ASSEMBLIES_DIR="$(grep -E '^\s*assembliesDir:' "$REPO_ROOT/sts2.local.yaml" | head -1 | sed 's/.*assembliesDir:[[:space:]]*//')"
GAME_PATH="$(grep -E '^\s*path:' "$REPO_ROOT/sts2.local.yaml" | head -1 | sed 's/.*path:[[:space:]]*//')"
[ -n "$ASSEMBLIES_DIR" ] || die "could not read game.assembliesDir out of $REPO_ROOT/sts2.local.yaml"

cat > "$CONFIG" <<YAML
game:
  path: $GAME_PATH
  assembliesDir: $ASSEMBLIES_DIR
  # No launchWrapper here: gamescope is already running and this launch goes INTO it through DISPLAY.
  # sts2 refuses a named instance that inherits a display without a wrapper; this display is private.
  allowWindow: true
  launchArgs: ["--display-driver", "x11"]
  disableBackgroundThrottle: true
  launchEnv:
    COUCHCOOP_CACHE_ROOT: $CACHE_ROOT
    # Spelled exactly as CouchCoopGeoclipProvider.OnDemandEnvVar spells it — ONDEMAND, one word. It is an
    # opt-OUT switch (anything but "0" is on), so this line is documentation of intent as much as configuration.
    COUCHCOOP_GEOCLIP_ONDEMAND: "1"
    # Sts2RenderPhaseProfile.ProfileEnvVar. On by default; pinned here because the host half of the gate IS the
    # phase split, and a run with it off would report phases:null on every bake.
    SPIRECTL_RENDER_PHASE_PROFILE: "1"
    SPIRECTL_SPINE_GEOCLIP_LOG_GODOT: "1"
    # No --prerender-spines and no COUCHCOOP_SPINE_BENCH: every leg must be an ON-DEMAND cold produce through
    # the route a real client uses, not a prerendered cache hit and not the re-bake bench route.
instances:
  dir: $RUN_DIR/instances
  symlinkUserDataDirs: []
YAML

# ---------------------------------------------------------------------------------------------------------
# The compositor
# ---------------------------------------------------------------------------------------------------------
# THE WAYLAND TRAP, the same one scripts/run-gpu.sh documents: with WAYLAND_DISPLAY still set, a client's Ozone
# or SDL auto-detection prefers Wayland and sails straight past the private display onto the real desktop.
GS_START_MS=$(date +%s%3N)
env -u DISPLAY -u WAYLAND_DISPLAY XDG_SESSION_TYPE=x11 \
  setsid gamescope --backend headless -W "$WIDTH" -H "$HEIGHT" -w "$WIDTH" -h "$HEIGHT" \
  -- sh -c 'echo "GAMESCOPE_CHILD_DISPLAY=$DISPLAY"; sleep infinity' \
  > "$GS_LOG" 2>&1 &
GS_PID=$!
echo "$GS_PID" > "$GS_PIDFILE"

# Wait for gamescope's OWN XWayland to announce a display, rather than sleeping a guessed interval.
GS_DISPLAY=""
for _ in $(seq 1 200); do
  GS_DISPLAY="$(grep -oE 'GAMESCOPE_CHILD_DISPLAY=:[0-9]+' "$GS_LOG" 2>/dev/null | head -1 | cut -d= -f2 || true)"
  [ -n "$GS_DISPLAY" ] && break
  [ -d "/proc/$GS_PID" ] || { echo "--- gamescope log ---" >&2; cat "$GS_LOG" >&2; die "gamescope exited before it produced a display"; }
  sleep 0.1
done
[ -n "$GS_DISPLAY" ] || { cat "$GS_LOG" >&2; die "gamescope produced no XWayland display within 20 s"; }
GS_START_TICKS="$(proc_start_ticks "$GS_PID")"
[ -n "$GS_START_TICKS" ] || die "gamescope exited before its process identity could be recorded"
echo "$GS_START_TICKS" > "$GS_STARTFILE"
GS_READY_MS=$(( $(date +%s%3N) - GS_START_MS ))

# The compositor's own statement of which GPU it bound. This is the positive GPU evidence the bench requires;
# without it the bench refuses to reach a verdict rather than assuming hardware.
VULKAN_DEVICE="$(grep -oE "selecting physical device '[^']+'" "$GS_LOG" | head -1 | sed "s/.*'\\(.*\\)'/\\1/" || true)"

echo "bring-up: gamescope ready on DISPLAY=$GS_DISPLAY in ${GS_READY_MS} ms (device: ${VULKAN_DEVICE:-UNKNOWN})"

if [ "$PLAN_ONLY" = "1" ]; then
  echo "bring-up: --plan, so the game is NOT launched. Config written to $CONFIG"
  exit 0
fi

# ---------------------------------------------------------------------------------------------------------
# The instance
# ---------------------------------------------------------------------------------------------------------
GAME_START_MS=$(date +%s%3N)
env -u WAYLAND_DISPLAY XDG_SESSION_TYPE=x11 DISPLAY="$GS_DISPLAY" \
  sts2 --config "$CONFIG" --instance "$INSTANCE" game launch \
  > "$RUN_DIR/launch.json" 2> "$RUN_DIR/launch.err" \
  || { echo "--- launch stderr ---" >&2; tail -40 "$RUN_DIR/launch.err" >&2; die "game launch failed"; }
GAME_READY_MS=$(( $(date +%s%3N) - GAME_START_MS ))
require_live_gamescope "$GS_START_TICKS"

USER_DIR="$(python3 -c 'import json,sys;print(json.load(open(sys.argv[1]))["userDir"])' "$RUN_DIR/instances/$INSTANCE/instance.json" 2>/dev/null || true)"
PORT_FILE="$USER_DIR/SlayTheSpire2/couch-coop/browser-port"
GAME_PID="$(python3 -c 'import json,sys;print(json.load(open(sys.argv[1])).get("pid",""))' "$PORT_FILE" 2>/dev/null || true)"
RSS_KB="$(awk '/VmRSS/{print $2}' "/proc/$GAME_PID/status" 2>/dev/null || true)"

# WAIT FOR THE GAME'S OWN MAIN MENU before calling the instance up. `game launch` returns once the bridge answers,
# which is seconds before the boot flow finishes: the game preloads its main-menu assets and only then replaces the
# root scene with its own main menu. A fixture loaded in that window builds its lobby first and is then thrown away
# by the boot flow's main menu, so the host sits on a plain main menu and every couch join is answered as a
# direct-only view (no seat, nothing in the log). Slow startups made that the common case: a workshop library
# that started loading cleanly added seconds to the boot. Only the boot flow logs `Time to main menu: <n>ms`, once,
# after the swap (any main menu, a fixture's included, logs the `(Godot ticks)` variant), into a godot.log the
# engine rotated at start, so neither a fixture nor an earlier launch can satisfy the wait.
GAME_LOG="$USER_DIR/SlayTheSpire2/logs/godot.log"
MAIN_MENU_TIMEOUT_MS="${BRINGUP_MAIN_MENU_TIMEOUT_MS:-180000}"
MAIN_MENU_START_MS=$(date +%s%3N)
until grep -q '\[Startup\] Time to main menu: ' "$GAME_LOG" 2>/dev/null; do
  [ -n "$GAME_PID" ] && [ ! -d "/proc/$GAME_PID" ] && die "the game exited before reaching its main menu (log: $GAME_LOG)"
  [ $(( $(date +%s%3N) - MAIN_MENU_START_MS )) -lt "$MAIN_MENU_TIMEOUT_MS" ] \
    || die "the game did not reach its main menu within ${MAIN_MENU_TIMEOUT_MS} ms (log: $GAME_LOG)"
  sleep 0.5
done
MAIN_MENU_MS=$(( $(date +%s%3N) - GAME_START_MS ))
require_live_gamescope "$GS_START_TICKS"

if [ -n "$RECORD" ]; then
  if [ -n "$VULKAN_DEVICE" ]; then VULKAN_JSON="\"$VULKAN_DEVICE\""; else VULKAN_JSON="null"; fi
  cat > "$RECORD" <<JSON
{
  "schema": "geoclip-bringup/1",
  "instance": "$INSTANCE",
  "display": "$GS_DISPLAY",
  "gamescopePid": $GS_PID,
  "gamescopeStartTicks": $GS_START_TICKS,
  "gamescopeLog": "$GS_LOG",
  "vulkanDevice": $VULKAN_JSON,
  "compositorStartupMs": $GS_READY_MS,
  "gameLaunchMs": $GAME_READY_MS,
  "gameMainMenuMs": $MAIN_MENU_MS,
  "gameRssKb": ${RSS_KB:-null},
  "config": "$CONFIG",
  "cacheRoot": "$CACHE_ROOT",
  "portFile": "$PORT_FILE",
  "note": "Startup, not lane cost. The bench runs against an already-running instance and excludes every number here from both gate metrics."
}
JSON
fi

cat <<SUMMARY
bring-up: instance $INSTANCE is up.
  DISPLAY        $GS_DISPLAY   (private gamescope, headless backend, no desktop surface)
  GPU            ${VULKAN_DEVICE:-UNKNOWN}
  compositor     ${GS_READY_MS} ms
  game launch    ${GAME_READY_MS} ms, RSS ${RSS_KB:-?} kB
  main menu      ${MAIN_MENU_MS} ms after launch start
  port file      $PORT_FILE
  cache root     $CACHE_ROOT
Next, with the live lock still held:
  sts2 --config $CONFIG --instance $INSTANCE dev fixture load <an ironclad fixture>
  sts2 --config $CONFIG --instance $INSTANCE dev console fight KNIGHTS_ELITE
  # record the ACTUAL roster, write it into a probe dataset, then run the bench.
SUMMARY
