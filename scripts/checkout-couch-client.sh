#!/usr/bin/env bash
# Clone godot-couch-client into DIR for a workflow job: the mod compiles the shared host library's C#
# declarations from it and builds its host library and hosted web client.
#   usage: scripts/checkout-couch-client.sh DIR
# The commit is release-dependencies.json's pin, or COUCHCOOP_COUCH_CLIENT_COMMIT when a dispatched check
# replaces it for one run.
set -euo pipefail
repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
if [[ $# -ne 1 || -z $1 ]]; then
  echo 'usage: scripts/checkout-couch-client.sh DIR' >&2
  exit 2
fi
pins="${COUCHCOOP_RELEASE_DEPENDENCIES:-$repo_root/release-dependencies.json}"
url="$(jq -er '.dependencies["godot-couch-client"].repository' "$pins")"
commit="${COUCHCOOP_COUCH_CLIENT_COMMIT:-$(jq -er '.dependencies["godot-couch-client"].commit' "$pins")}"
# That repository uses the SHA-256 object format, so its commit ids have 64 digits.
[[ $commit =~ ^([0-9a-f]{40}|[0-9a-f]{64})$ ]] || {
  echo "checkout-couch-client: not a full commit id: $commit" >&2
  exit 1
}
git clone --quiet "$url" "$1"
git -C "$1" checkout --quiet --detach "$commit"
[[ "$(git -C "$1" rev-parse HEAD)" == "$commit" ]] || {
  echo "checkout-couch-client: $commit did not resolve" >&2
  exit 1
}
[[ -f "$1/host/scripts/build.sh" ]] || {
  echo "checkout-couch-client: godot-couch-client at $commit has no host/, the shared host library" >&2
  exit 1
}
[[ -x "$1/scripts/build-hosted-web.sh" ]] || {
  echo "checkout-couch-client: godot-couch-client at $commit has no executable scripts/build-hosted-web.sh" >&2
  exit 1
}
echo "godot-couch-client at $commit"
