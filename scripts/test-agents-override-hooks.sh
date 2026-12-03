#!/usr/bin/env bash
# Exercise the instruction refresh hooks in a scratch repo with a linked worktree.
set -uo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/.." || exit 1
SOURCE="$PWD"
TMP="$(mktemp -d)" || exit 1
trap 'rm -rf "$TMP"' EXIT
export GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null

pass=0; fail=0
ok() { # ok <desc> <cmd…>
  local desc="$1"; shift
  if "$@" >/dev/null 2>&1; then pass=$((pass+1))
  else fail=$((fail+1)); printf 'FAIL  %s\n' "$desc" >&2; fi
}

MAIN="$TMP/main"
WT="$TMP/linked"
git init -q -b main "$MAIN" || exit 1
git -C "$MAIN" config user.email t@example.com
git -C "$MAIN" config user.name t
git -C "$MAIN" config core.hooksPath scripts/githooks
mkdir -p "$MAIN/scripts" "$MAIN/private" "$TMP/agent-rules"
cp -a "$SOURCE/scripts/githooks" "$MAIN/scripts/"
cp "$SOURCE/scripts/gen-agents-override.sh" "$MAIN/scripts/"
# This fixture exercises only the post-operation hooks.
rm -f "$MAIN/scripts/githooks/commit-msg"
printf '# Public rules\n' > "$MAIN/AGENTS.md"
printf '# Private rules\n' > "$MAIN/private/AGENTS.md"
printf '# Shared rules\n' > "$TMP/agent-rules/sts2-family.md"
git -C "$MAIN" add AGENTS.md scripts || exit 1
ok "initial commit succeeds" git -C "$MAIN" commit -qm init
ok "post-commit generates the override" grep -qxF '# Public rules' "$MAIN/AGENTS.override.md"

git -C "$MAIN" worktree add -q --detach "$WT" HEAD || exit 1
ln -s "$MAIN/private" "$WT/private"
printf '# Updated public rules\n' > "$MAIN/AGENTS.md"
git -C "$MAIN" commit -qam update || exit 1
ok "checkout in a linked worktree succeeds" git -C "$WT" checkout -q --detach main
ok "post-checkout refreshes public rules" grep -qxF '# Updated public rules' "$WT/AGENTS.override.md"
ok "post-checkout reads linked private rules" grep -qxF '# Private rules' "$WT/AGENTS.override.md"
ok "post-checkout finds shared rules beside the main checkout" \
  grep -qxF '# Shared rules' "$WT/AGENTS.override.md"

printf '# Merged public rules\n' > "$MAIN/AGENTS.md"
git -C "$MAIN" commit -qam next || exit 1
ok "a fast-forward merge succeeds" git -C "$WT" merge -q --ff-only main
ok "post-merge refreshes the override" grep -qxF '# Merged public rules' "$WT/AGENTS.override.md"

# Enable only post-rewrite so an amend cannot pass through post-commit alone.
mkdir "$TMP/rewrite-hooks"
ok "post-rewrite can be installed" \
  cp -L "$WT/scripts/githooks/post-rewrite" "$TMP/rewrite-hooks/post-rewrite"
printf '# Amended public rules\n' > "$WT/AGENTS.md"
ok "amending a commit succeeds" \
  git -C "$WT" -c core.hooksPath="$TMP/rewrite-hooks" commit -qa --amend --no-edit
ok "post-rewrite refreshes the override" grep -qxF '# Amended public rules' "$WT/AGENTS.override.md"

cat > "$WT/scripts/gen-agents-override.sh" <<'EOF'
#!/usr/bin/env bash
touch generator-ran
echo 'synthetic generator failure' >&2
exit 42
EOF
git -C "$WT" checkout -q --detach HEAD > "$TMP/checkout.log" 2>&1
ok "checkout succeeds even when the generator fails" test "$?" -eq 0
ok "post-checkout actually ran the failing generator" test -f "$WT/generator-ran"
ok "post-checkout hides generator diagnostics" test ! -s "$TMP/checkout.log"

mkdir -p "$WT/subdir/scripts"
cp "$WT/scripts/gen-agents-override.sh" "$WT/subdir/scripts/"
ok "a hook run outside the repo root returns success" \
  bash -c 'cd "$1" && bash ../scripts/githooks/post-commit' _ "$WT/subdir"
ok "a hook run outside the repo root skips generation" test ! -e "$WT/subdir/generator-ran"

if [ "$fail" -eq 0 ]; then
  echo "agents override hook self-test: $pass checks passed, 0 failures"
else
  echo "agents override hook self-test: $pass passed, $fail FAILED" >&2
  exit 1
fi
