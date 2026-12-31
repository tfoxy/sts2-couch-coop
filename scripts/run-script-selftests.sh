#!/usr/bin/env bash
# The `script-selftests` leg of scripts/validate.sh: the hermetic self-tests of individual scripts.
#
# Every test listed here works in its own temp directory with stubbed tools: no game, no device, no
# network, and no write to a game install or to this checkout's tracked files. A test that needs any of
# those does not belong in this list. All tests run even after one fails, so one report shows every
# failure. Tests run with stdin closed and without the operator's global and system git config, so a
# fixture commit never waits on a signing key or a passphrase prompt.
#
#   scripts/run-script-selftests.sh            run them all
#   scripts/run-script-selftests.sh NAME...    run only these (paths under scripts/, e.g. lib/x.test.mjs)
set -uo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/.." || exit 1

tests=(
  test-agents-override-hooks.sh
  test-build-render-capture-fmod.sh
  test-build-render-stream.sh
  test-wasm-output-localize.sh
  test-mp5-bringup.sh
  test-package-release-macos.sh
  test-checkout-couch-client.sh
  test-render-capture-net-licenses.sh
  test-with-game-branch.sh
  test-audit-canvas-rich-text.mjs
  test-h15-native-arrival.mjs
  test-hand-landing-rest-fence.mjs
  test-live-qa-lock.mjs
  test-live-qa-lock-zombie.mjs
  test-mirror-recording-options.mjs
  test-replay-timing.mjs
  test-repro-recording.mjs
  test-serve-res-root.mjs
  test-touch-live-config.mjs
  test-codex-check.py
  test-worktree-tools.py
  test-claude-guard.sh
  test-install-agent-config.sh
  test-collect-changelog.sh
  test-release-body.sh
  test-render-workshop-localizations.sh
  test-workshop-discussions.sh
  test-upload-workshop-release.sh
  test-stamp-local-mod.sh
  test-probe-five-player-run.mjs
  test-probe-steam-host-join.mjs
  test-replay-repro-seat.mjs
  test-replay-repro-session.mjs
  test-review-sandbox.py
  test-cut-release.sh
  test-run-session-soak.mjs
  test-measure-still-particles.mjs
  lib/test-renderer-source-roots.sh
  lib/test-game-free-hosted-server.py
  lib/h17-client-confirm-readiness.test.mjs
  lib/gsw-source-resolver.test.mjs
  lib/presentation-source-resolver.test.mjs
  lib/repo-layout.test.mjs
  lib/trim-instance.test.mjs
)

if [ $# -gt 0 ]; then
  for name in "$@"; do
    printf '%s\n' "${tests[@]}" | grep -qxF "$name" || { echo "not a listed self-test: $name" >&2; exit 2; }
  done
  tests=("$@")
fi

scratch="$(mktemp -d)" || exit 1
trap 'rm -rf "$scratch"' EXIT

failed=()
for name in "${tests[@]}"; do
  case "$name" in
    *.test.mjs) cmd=(node --test "scripts/$name") ;;
    *.sh)  cmd=(bash "scripts/$name") ;;
    *.mjs) cmd=(node "scripts/$name") ;;
    *.py)  cmd=(python3 "scripts/$name") ;;
  esac
  env=(GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null)
  # This one checks the installer's signing-key branch through fake HOMEs with their own .gitconfig,
  # and turns signing off in its own fixture repos, so the global config has to stay readable for it.
  [ "$name" = test-install-agent-config.sh ] && env=(-u GIT_CONFIG_GLOBAL GIT_CONFIG_NOSYSTEM=1)
  # A scratch HOME keeps these independent of the operator's profile: test-mp5-bringup.sh would also
  # round-trip the real settings.save (a read-only check for a person at a terminal), and the release
  # and soak fixtures must never see the operator's own tool config.
  case "$name" in
    test-mp5-bringup.sh|test-cut-release.sh|test-run-session-soak.mjs) env+=(HOME="$scratch/home") ;;
  esac
  log="$scratch/${name//\//_}.log"
  start=$SECONDS
  if env "${env[@]}" "${cmd[@]}" < /dev/null > "$log" 2>&1; then
    printf '%s: ok (%ss)\n' "$name" "$((SECONDS - start))"
  else
    status=$?
    printf '%s: FAILED (exit %s)\n' "$name" "$status"
    sed 's/^/    /' "$log"
    failed+=("$name")
  fi
done

if [ ${#failed[@]} -gt 0 ]; then
  printf 'script-selftests: %s of %s failed: %s\n' "${#failed[@]}" "${#tests[@]}" "${failed[*]}" >&2
  exit 1
fi
printf 'script-selftests: %s passed\n' "${#tests[@]}"
