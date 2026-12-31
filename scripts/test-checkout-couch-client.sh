#!/usr/bin/env bash
# scripts/checkout-couch-client.sh against a local stand-in for godot-couch-client, without network.
set -euo pipefail
repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
scratch="$(mktemp -d)"
trap 'rm -rf "$scratch"' EXIT
unset COUCHCOOP_COUCH_CLIENT_COMMIT

source_repo="$scratch/source"
git init --quiet --object-format=sha256 "$source_repo"
commit() {
  git -C "$source_repo" add -A
  git -C "$source_repo" -c user.name=fixture -c user.email=fixture@invalid -c commit.gpgsign=false \
    commit --quiet --no-verify -m "$1"
  git -C "$source_repo" rev-parse HEAD
}
printf 'client\n' > "$source_repo/README"
without_host="$(commit 'without host')"
mkdir -p "$source_repo/host/scripts"
printf '#!/usr/bin/env bash\n' > "$source_repo/host/scripts/build.sh"
host_only="$(commit 'with host')"
mkdir -p "$source_repo/scripts"
printf '#!/usr/bin/env bash\n' > "$source_repo/scripts/build-hosted-web.sh"
chmod +x "$source_repo/scripts/build-hosted-web.sh"
complete="$(commit 'with hosted web client')"

pin() {
  printf '{"dependencies":{"godot-couch-client":{"repository":"%s","commit":"%s"}}}\n' "$source_repo" "$1" \
    > "$scratch/pins.json"
}
checks=0
checkout() {
  rm -rf "$scratch/out"
  COUCHCOOP_RELEASE_DEPENDENCIES="$scratch/pins.json" \
    bash "$repo_root/scripts/checkout-couch-client.sh" "$scratch/out" > "$scratch/log" 2>&1
}
expect_commit() {
  checkout || { cat "$scratch/log" >&2; echo "FAIL: $1" >&2; exit 1; }
  [[ "$(git -C "$scratch/out" rev-parse HEAD)" == "$2" ]] || { echo "FAIL: $1: wrong commit" >&2; exit 1; }
  checks=$((checks + 1))
}
expect_failure() {
  if checkout; then echo "FAIL: accepted $1" >&2; exit 1; fi
  grep -Fq "$2" "$scratch/log" || { cat "$scratch/log" >&2; echo "FAIL: $1: wrong reason" >&2; exit 1; }
  checks=$((checks + 1))
}

pin "$complete"
expect_commit 'the pin' "$complete"
COUCHCOOP_COUCH_CLIENT_COMMIT='' expect_commit 'an empty replacement keeps the pin' "$complete"
pin "$host_only"
expect_failure 'a pin without the hosted page' 'scripts/build-hosted-web.sh'
pin "$without_host"
expect_failure 'a pin without the host library' 'has no host/'
COUCHCOOP_COUCH_CLIENT_COMMIT="$complete" expect_commit 'the replacement commit' "$complete"
COUCHCOOP_COUCH_CLIENT_COMMIT=main expect_failure 'a branch name' 'not a full commit id'
echo "couch client checkout: $checks checks passed"
