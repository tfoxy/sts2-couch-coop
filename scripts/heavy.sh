#!/usr/bin/env bash
# Run a CPU- or memory-heavy command through rig's machine-wide admission queue (`rig exec`), so parallel
# lanes queue instead of oversubscribing the machine. Callers never need to know: package scripts and
# build/test/validate entry points call this once.
#   usage: scripts/heavy.sh <label> [rig exec options...] -- <command...>
# - Inside an already admitted job (a live ancestor's hold) the command runs directly: no second slot.
# - Without rig on PATH the command runs directly after a one-line warning.
# - RIG_HEAVY_DISABLE=1 bypasses the queue.
# - Exit 75 from rig means a queue timeout, not a test failure: retry.
set -euo pipefail
HEAVY_PREFIX=sts2

if [ $# -lt 3 ]; then
	echo "usage: heavy.sh <label> [rig exec options...] -- <command...>" >&2
	exit 2
fi
label=$1
shift
opts=()
plain=1 # no options that need their own hold (ext locks, the whole machine)
while [ $# -gt 0 ] && [ "$1" != -- ]; do
	case $1 in
	--ext | --ext=* | --cpu=all) plain=0 ;;
	--cpu) [ "${2:-}" != all ] || plain=0 ;;
	esac
	opts+=("$1")
	shift
done
if [ "${1:-}" != -- ] || [ $# -lt 2 ]; then
	echo "heavy.sh: expected -- <command...>" >&2
	exit 2
fi
shift

[ -z "${RIG_HEAVY_DISABLE:-}" ] || exec "$@"

# Nested inside an admitted job: its hold file exists and its owner is one of our ancestors.
heavy_held() {
	[ -n "${RIG_EXEC_HELD:-}" ] && [ -n "${RIG_HOLD_ID:-}" ] && [ -n "${RIG_HOLD_PID:-}" ] || return 1
	local dir="${RIG_STATE_DIR:-${XDG_RUNTIME_DIR:+$XDG_RUNTIME_DIR/rig-lease}}"
	[ -f "${dir:-/tmp/rig-lease-$(id -u)}/hold-$RIG_HOLD_ID.json" ] || return 1
	local pid=$$ stat
	while [ "$pid" -gt 1 ]; do
		[ "$pid" != "$RIG_HOLD_PID" ] || return 0
		read -r stat <"/proc/$pid/stat" 2>/dev/null || return 1
		stat=${stat##*) }
		set -- $stat
		pid=$2
	done
	return 1
}
if [ "$plain" = 1 ] && heavy_held; then
	exec "$@"
fi
if command -v rig >/dev/null 2>&1; then
	exec rig exec --label "$HEAVY_PREFIX:$label" "${opts[@]}" -- "$@"
fi
echo "heavy.sh: rig not found; running $label without the admission queue" >&2
exec "$@"
