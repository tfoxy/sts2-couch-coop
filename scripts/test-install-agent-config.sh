#!/usr/bin/env bash
# Self-test for scripts/install-agent-config.sh and its generators.
#
# Everything happens in a scratch clone and its detached worktrees under mktemp -d. The installer
# can write shared Git config and private/.shared there without touching the source checkout.
# Copy the working-tree scripts/, agents/ and skills/ to gate uncommitted work rather than HEAD.
#
# The `--user` half is hermetic: a fake $HOME plus a stub `codex` on PATH that records its argv.
# The test uses a scratch project memory store too.
#
# DSH role-preset generation uses the committed fixture through DSH_PRESET_FILE, so it does not
# depend on the installed harness. The launcher composition check is skipped when dsh or a web
# profile is unavailable.

set -uo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/.."
REPO="$PWD"
REAL_HOME="${HOME:-}"

pass=0; fail=0
eq() { # eq <desc> <want> <got>
  if [ "$2" = "$3" ]; then pass=$((pass+1))
  else fail=$((fail+1)); printf 'FAIL  %s\n        want: %s\n        got:  %s\n' "$1" "$2" "$3" >&2; fi
}
ok() { # ok <desc> <cmd…>
  local desc="$1"; shift
  if "$@" >/dev/null 2>&1; then pass=$((pass+1))
  else fail=$((fail+1)); printf 'FAIL  %s\n' "$desc" >&2; fi
}
die() { printf 'setup failed: %s\n' "$1" >&2; exit 1; }

tomlq() { # tomlq <file> <python expr over `d`>
  python3 -c 'import sys,tomllib; d=tomllib.load(open(sys.argv[1],"rb")); print(eval(sys.argv[2]))' "$1" "$2"
}

TMP="$(mktemp -d)" || die "mktemp"
trap 'rm -rf "$TMP"' EXIT
MAIN="$TMP/main"
MEMORY="$MAIN/.agents/memory"
WT="$TMP/wt"
WT2="$TMP/wt2"
WT3="$TMP/wt3"

git clone -q --shared --no-checkout -- "$REPO" "$MAIN" || die "clone scratch repo"
printf '{"mcpServers":{"main-only":{"command":"main-cmd"}}}\n' > "$MAIN/.mcp.json"
git -C "$MAIN" worktree add --detach "$WT" HEAD >/dev/null 2>&1 || die "git worktree add"
for d in scripts agents skills; do
  [ -d "$REPO/$d" ] || continue
  mkdir -p "$WT/$d"
  cp -a "$REPO/$d/." "$WT/$d/" || die "copy $d"
done
# A fixture agent, so the generator checks below hold whichever agents this repo keeps public.
mkdir -p "$WT/agents"
printf -- '---\nname: fixture-role\ndescription: A fixture agent.\n---\n\n# Fixture role\n\nSee [x](../docs/x.md).\n' \
  > "$WT/agents/fixture-role.md"
# The shipped DSH standard preset is versioned with the installed harness; use the
# committed fixture so role-preset generation is deterministic and hermetic.
export DSH_PRESET_FILE="$WT/scripts/test-support/dsh-standard.patch.yml"

# ---------------------------------------------------------------------------------------------
# Fixtures the installer has to cope with.
# ---------------------------------------------------------------------------------------------
# Sibling repos live next to the checkout; each EXTRA_SKILLS path resolves beside $WT.
mkdir -p "$TMP/spirectl/skills/spirectl" "$TMP/godot-qa/skills/godot-qa" \
  "$TMP/godot-scenewire/private/skills/scenewire-wgpu-renderer"
printf -- '---\nname: spirectl\ndescription: stub\n---\n' > "$TMP/spirectl/skills/spirectl/SKILL.md"
printf -- '---\nname: godot-qa\ndescription: stub\n---\n' > "$TMP/godot-qa/skills/godot-qa/SKILL.md"
printf -- '---\nname: scenewire-wgpu-renderer\ndescription: stub\n---\n' \
  > "$TMP/godot-scenewire/private/skills/scenewire-wgpu-renderer/SKILL.md"

# A locally installed skill is a REAL directory and must never be replaced by a symlink.
mkdir -p "$WT/.claude/skills/godot-qa"
printf 'local\n' > "$WT/.claude/skills/godot-qa/MARKER"

# Symlinks left behind by a deleted agent or skill. The installer must prune both of these, and must
# leave a still-valid symlink and a real directory in those same directories alone.
mkdir -p "$WT/.claude/agents" "$WT/.agents/skills" "$WT/.claude/skills/kept-real-dir"
ln -s ../../agents/deleted-agent.md "$WT/.claude/agents/deleted-agent.md"
ln -s ../../skills/deleted-skill    "$WT/.agents/skills/deleted-skill"
ln -s ../../AGENTS.md               "$WT/.claude/agents/kept-link.md"
printf -- '---\nname: kept-real-dir\ndescription: stub\n---\n' > "$WT/.claude/skills/kept-real-dir/SKILL.md"

# Pre-existing settings that must survive the jq merges.
printf '%s' '{"permissions":{"allow":["Bash(echo:*)"]}}' > "$WT/.claude/settings.local.json"
ORCHESTRATION_GUARD="python3 \"$TMP/orchestration/scripts/agent_guard.py\""
jq -n --arg guard "$ORCHESTRATION_GUARD" '{hooks: {PreToolUse: [
  {matcher: "Write", hooks: [{type: "command", command: "echo other"}]},
  {matcher: "Bash", hooks: [{type: "command", command: $guard}, {type: "command", command: "echo shared"}]},
  {matcher: "Bash", hooks: [{type: "command", command: $guard}]}
]}}' > "$WT/.claude/settings.json"
mkdir -p "$WT/.codex"
jq -n --arg guard "$ORCHESTRATION_GUARD" '{hooks: {PreToolUse: [
  {matcher: "^Bash$", hooks: [{type: "command", command: $guard}]}
]}}' > "$WT/.codex/hooks.json"

# NOTE: no /.mcp.json is seeded here on purpose — a fresh worktree genuinely has none, and the first
# install has to be the one that links the main checkout's copy in.

echo "== install (repo-local, no --user) =="
INSTALL_LOG="$TMP/install.log"
FAKEHOME_RO="$TMP/home-untouched"
mkdir -p "$FAKEHOME_RO/.claude/agents" "$FAKEHOME_RO/.claude/skills/user-skill"
printf '# user rules\n' > "$FAKEHOME_RO/.claude/CLAUDE.md"
printf -- '---\nname: user-agent\ndescription: A user-level agent.\n---\n\n# User agent\n\nUser body.\n' \
  > "$FAKEHOME_RO/.claude/agents/user-agent.md"
printf -- '---\nname: user-skill\ndescription: A user-level skill.\n---\n' \
  > "$FAKEHOME_RO/.claude/skills/user-skill/SKILL.md"
cat > "$FAKEHOME_RO/.claude.json" <<JSON
{"mcpServers": {"user-only": {"command": "user-cmd", "args": ["--user"]}},
 "projects": {"$(realpath "$WT")": {"mcpServers": {"project-user-only": {"command": "project-user-cmd"}}}}}
JSON
env HOME="$FAKEHOME_RO" bash "$WT/scripts/install-agent-config.sh" > "$INSTALL_LOG" 2>&1
eq "installer exits 0" 0 "$?"
ok "no .codex writes without --user" test ! -e "$FAKEHOME_RO/.codex"
ok "no .agents writes without --user" test ! -e "$FAKEHOME_RO/.agents"
ok "no .dsh writes in the home without --user" test ! -e "$FAKEHOME_RO/.dsh"
ok "no .gemini writes without --user" test ! -e "$FAKEHOME_RO/.gemini"

echo "== Claude Code layout =="
for f in "$WT"/agents/*.md; do
  [ -e "$f" ] || continue
  n="$(basename "$f")"
  ok ".claude/agents/$n is a symlink"      test -L "$WT/.claude/agents/$n"
  ok ".claude/agents/$n resolves"          test -e "$WT/.claude/agents/$n"
done
for d in "$WT"/skills/*/; do
  [ -e "$d" ] || continue
  n="$(basename "$d")"
  ok ".claude/skills/$n resolves"          test -e "$WT/.claude/skills/$n"
  ok ".agents/skills/$n resolves"          test -e "$WT/.agents/skills/$n"
done
ok "sibling skill .agents/skills/spirectl is a symlink"  test -L "$WT/.agents/skills/spirectl"
ok "sibling skill .agents/skills/spirectl resolves"      test -e "$WT/.agents/skills/spirectl/SKILL.md"
ok "sibling skill .agents/skills/godot-qa resolves"      test -e "$WT/.agents/skills/godot-qa/SKILL.md"
ok "sibling skill .agents/skills/scenewire-wgpu-renderer is a symlink" \
  test -L "$WT/.agents/skills/scenewire-wgpu-renderer"
ok "sibling skill .agents/skills/scenewire-wgpu-renderer resolves" \
  test -e "$WT/.agents/skills/scenewire-wgpu-renderer/SKILL.md"
ok "sibling skill .claude/skills/scenewire-wgpu-renderer resolves" \
  test -e "$WT/.claude/skills/scenewire-wgpu-renderer/SKILL.md"
ok "a real skill dir is not replaced"                    test -f "$WT/.claude/skills/godot-qa/MARKER"
ok "a real skill dir stays a real dir"                   test ! -L "$WT/.claude/skills/godot-qa"

echo "== DSH overlay =="
PATCH="$WT/.dsh/profile.patch.yml"
ok ".dsh/profile.patch.yml exists" test -f "$PATCH"
ok "a user MCP server is present"              grep -qx '    - id: agentcfg-mcp-user-only' "$PATCH"
ok "a project-scoped MCP server is present"    grep -qx '    - id: agentcfg-mcp-project-user-only' "$PATCH"
for f in "$FAKEHOME_RO/.claude/agents/user-agent.md" "$WT"/agents/*.md "$WT"/private/agents/*.md; do
  [ -e "$f" ] || continue
  n="$(basename "$f" .md)"
  ok "role preset $n"                          grep -qx "    - id: agentcfg-preset-$n" "$PATCH"
done
ok "the role tool is present"                  grep -q 'toolName: subagent_role' "$PATCH"
ok "a role body is inlined as the persona"     grep -q '# Fixture role' "$PATCH"
ok "the shipped persona was replaced"          bash -c '! grep -q "You are a coding agent" "$1"' _ "$PATCH"
ok "the DSH generator self-test passes"        python3 "$WT/scripts/test-gen-dsh-config.py"

echo "== .agents config =="
ok ".agents/agents/fixture-role.md exists"     test -f "$WT/.agents/agents/fixture-role.md"
ok "…with subagent: true"                      grep -qxF 'subagent: true' "$WT/.agents/agents/fixture-role.md"
ok "…with mainAgent: false"                    grep -qxF 'mainAgent: false' "$WT/.agents/agents/fixture-role.md"
ok "…with rewritten links"                     grep -qF '[x](docs/x.md)' "$WT/.agents/agents/fixture-role.md"
ok ".agents/skills.json exists"                test -f "$WT/.agents/skills.json"
eq ".agents/skills.json points at .sibling-skills" ".agents/.sibling-skills" \
  "$(jq -r '.entries[0].path' "$WT/.agents/skills.json")"
ok "sibling skill spirectl mirrored"           test -f "$WT/.agents/.sibling-skills/spirectl/SKILL.md"
ok "sibling skill godot-qa mirrored"           test -f "$WT/.agents/.sibling-skills/godot-qa/SKILL.md"
ok "sibling skill scenewire-wgpu-renderer mirrored" \
  test -f "$WT/.agents/.sibling-skills/scenewire-wgpu-renderer/SKILL.md"
ok ".agents/plugins/repo-mcp includes project-user-only" \
  jq -e '.mcpServers["project-user-only"].command == "project-user-cmd"' \
  "$WT/.agents/plugins/repo-mcp/mcp_config.json"
ok ".agents/plugins/repo-mcp includes main-only" \
  jq -e '.mcpServers["main-only"].command == "main-cmd"' \
  "$WT/.agents/plugins/repo-mcp/mcp_config.json"
ok ".agents/hooks.json registers PreToolUse" \
  jq -e '.["repo-guard"].PreToolUse[0].matcher == "run_command"' "$WT/.agents/hooks.json"

echo "== dangling links =="
ok "a dangling .claude/agents symlink is pruned" test ! -L "$WT/.claude/agents/deleted-agent.md"
ok "a dangling .agents/skills symlink is pruned" test ! -L "$WT/.agents/skills/deleted-skill"
ok "…and each removal is printed"                grep -q 'removed .claude/agents/deleted-agent.md' "$INSTALL_LOG"
ok "…for both directories"                       grep -q 'removed .agents/skills/deleted-skill' "$INSTALL_LOG"
ok "a still-valid symlink is kept"               test -L "$WT/.claude/agents/kept-link.md"
ok "…and it still resolves"                      test -e "$WT/.claude/agents/kept-link.md"
ok "a real directory is left alone"              test -f "$WT/.claude/skills/kept-real-dir/SKILL.md"
ok "…and stays a real directory"                 test ! -L "$WT/.claude/skills/kept-real-dir"

echo "== settings =="
eq "settings.json keeps exactly one guard hook" 1 \
  "$(jq '[.hooks.PreToolUse[].hooks[] | select(.command | test("claude-guard-bash"))] | length' "$WT/.claude/settings.json")"
eq "settings.json preserves a foreign hook" "echo other" \
  "$(jq -r '[.hooks.PreToolUse[].hooks[] | select(.command == "echo other")][0].command' "$WT/.claude/settings.json")"
eq "settings.json removes orchestration guards" 0 \
  "$(jq '[.hooks.PreToolUse[].hooks[] | select(.command | contains("agent_guard.py"))] | length' "$WT/.claude/settings.json")"
eq "settings.json preserves hooks sharing the orchestration matcher" "echo shared" \
  "$(jq -r '[.hooks.PreToolUse[].hooks[] | select(.command == "echo shared")][0].command' "$WT/.claude/settings.json")"
eq "settings.json drops empty hook groups" 0 \
  "$(jq '[.hooks.PreToolUse[] | select(.hooks | length == 0)] | length' "$WT/.claude/settings.json")"
eq "settings.local.json autoMemoryDirectory" "$MEMORY" \
  "$(jq -r '.autoMemoryDirectory' "$WT/.claude/settings.local.json")"
eq "settings.local.json preserves pre-existing keys" "Bash(echo:*)" \
  "$(jq -r '.permissions.allow[0]' "$WT/.claude/settings.local.json")"

echo "== git hooks =="
# Relative, not absolute: the setting lives in the shared .git/config, so an absolute path would
# point every worktree at the main checkout's hook instead of its own.
eq "core.hooksPath is set, relative"  "scripts/githooks" "$(git -C "$WT" config --get core.hooksPath)"
eq "commit.template is set, relative" ".gitmessage"      "$(git -C "$WT" config --get commit.template)"
ok "the hook it points at exists here"     test -f "$WT/scripts/githooks/commit-msg"
ok "…and is executable"                    test -x "$WT/scripts/githooks/commit-msg"
ok "the pre-push hook is there too"        test -x "$WT/scripts/githooks/pre-push"
# Both branches, hermetically: the install above ran under a fake HOME with no git identity at all,
# which is exactly the no-signing-key case. Setting tag.gpgsign there would make `git tag` fail.
ok "tag.gpgsign is skipped without a signing key" \
  bash -c '! git -C "$1" config --local --get tag.gpgsign' _ "$WT"
ok "…and the installer says why"  grep -q 'skipped tag.gpgsign' "$INSTALL_LOG"
FAKEHOME_SIGN="$TMP/home-signing"
mkdir -p "$FAKEHOME_SIGN/.claude"
printf '# user rules\n' > "$FAKEHOME_SIGN/.claude/CLAUDE.md"
printf '[user]\n\tsigningkey = DEADBEEFDEADBEEF\n' > "$FAKEHOME_SIGN/.gitconfig"
env HOME="$FAKEHOME_SIGN" bash "$WT/scripts/install-agent-config.sh" > "$TMP/install-signing.log" 2>&1
eq "tag.gpgsign when a signing key exists" "true" "$(git -C "$WT" config --get tag.gpgsign)"
git -C "$MAIN" config --local --unset-all tag.gpgsign >/dev/null 2>&1

echo "== memory =="
ok ".agents/memory is a symlink"  test -L "$WT/.agents/memory"
eq ".agents/memory target" "$MEMORY" "$(readlink "$WT/.agents/memory")"
ok "the shared memory dir exists" test -d "$MEMORY"

echo "== codex TOML =="
for t in "$WT"/.codex/config.toml "$WT"/.codex/agents/*.toml; do
  ok "$(basename "$t") parses as TOML" python3 -c \
    'import sys,tomllib; tomllib.load(open(sys.argv[1],"rb"))' "$t"
done
for f in "$WT"/agents/*.md; do
  [ -e "$f" ] || continue
  n="$(basename "$f" .md)"
  toml="$WT/.codex/agents/$n.toml"
  ok "agents/$n.md -> .codex/agents/$n.toml" test -f "$toml"
  [ -f "$toml" ] || continue
  eq "$n: name"                 "$n"  "$(tomlq "$toml" 'd["name"]')"
  ok "$n: description non-empty" test -n "$(tomlq "$toml" 'd["description"]')"
  # developer_instructions must be the markdown body verbatim, with `](../` collapsed to `](`.
  want="$(python3 -c '
import re,sys
text = open(sys.argv[1], encoding="utf-8").read()
body = re.match(r"\A---\r?\n.*?\r?\n---[ \t]*\r?\n", text, re.DOTALL)
body = text[body.end():]
sys.stdout.write(re.sub(r"\]\(\.\./", "](", body).lstrip("\n").rstrip() + "\n")
' "$f")"
  eq "$n: developer_instructions == source body" "$want" "$(tomlq "$toml" 'd["developer_instructions"]')"
  eq "$n: registered in config.toml" "$WT/.codex/agents/$n.toml" \
    "$(tomlq "$WT/.codex/config.toml" "d['agents']['$n']['config_file']")"
done
eq "writable_roots contains the shared memory dir" "True" \
  "$(tomlq "$WT/.codex/config.toml" "'$MEMORY' in d['sandbox_workspace_write']['writable_roots']")"

# The main checkout is the opposite case: its memory dir is INSIDE the workspace, and declaring an
# in-workspace path writable makes codex-cli 0.132.0 bind-mount it read-only over the checkout —
# every sandboxed command there then fails with `bwrap: … Read-only file system`. $WT cannot stand
# in for a main checkout (its .agents/memory is a symlink pointing OUT of it), so the generator is
# run once against a scratch dir shaped like one: repo == main, with a real memory dir inside it.
MAINLIKE="$TMP/mainlike"
mkdir -p "$MAINLIKE/.agents/memory"
python3 "$WT/scripts/gen-codex-config.py" "$MAINLIKE" "$MAINLIKE" > /dev/null 2>&1
eq "generator exits 0 for a main-shaped checkout" 0 "$?"
ok "…and its .codex/config.toml parses"       python3 -c \
  'import sys,tomllib; tomllib.load(open(sys.argv[1],"rb"))' "$MAINLIKE/.codex/config.toml"
eq "…with no sandbox_workspace_write table"    "False" \
  "$(tomlq "$MAINLIKE/.codex/config.toml" "'sandbox_workspace_write' in d")"
ok "…and a comment saying why"                grep -q 'read-only' "$MAINLIKE/.codex/config.toml"

echo "== worktree /.mcp.json =="
ok "a worktree gets a symlink to the main checkout's /.mcp.json" test -L "$WT/.mcp.json"
eq "…pointing at the main checkout" "$MAIN/.mcp.json" "$(readlink "$WT/.mcp.json")"
ok "…and the generator picked it up" grep -qxF '[mcp_servers.main-only]' "$WT/.codex/config.toml"

# rm FIRST: writing to the path would follow the symlink and overwrite the main checkout's file.
rm -f "$WT/.mcp.json"
# A synthetic real file, covering every transport the generator claims to handle.
cat > "$WT/.mcp.json" <<'JSON'
{
  "mcpServers": {
    "chrome-devtools": {
      "type": "stdio",
      "command": "npx",
      "args": ["chrome-devtools-mcp@latest", "--headless"],
      "env": {}
    },
    "demo-env": { "command": "node", "args": ["server.js"], "env": { "API_MODE": "test", "TOKEN": "${DEMO_TOKEN}" } },
    "demo-http": {
      "type": "http",
      "url": "https://example.invalid/mcp",
      "headers": { "Authorization": "Bearer ${DEMO_TOKEN}", "X-Extra": "1" }
    },
    "demo-sse": { "type": "sse", "url": "https://example.invalid/sse" },
    "demo-weird": { "type": "carrier-pigeon", "url": "https://example.invalid/nope" }
  }
}
JSON
env HOME="$FAKEHOME_RO" bash "$WT/scripts/install-agent-config.sh" > "$TMP/install-mcp.log" 2>&1
eq "re-install over a real /.mcp.json exits 0" 0 "$?"
ok "a real /.mcp.json is never replaced by a symlink" test ! -L "$WT/.mcp.json"
ok "…and its content is untouched"                   grep -q 'carrier-pigeon' "$WT/.mcp.json"

echo "== codex mcp_servers =="
CFG="$WT/.codex/config.toml"
eq "chrome-devtools command"   "npx"  "$(tomlq "$CFG" "d['mcp_servers']['chrome-devtools']['command']")"
eq "chrome-devtools args[0]"   "chrome-devtools-mcp@latest" \
  "$(tomlq "$CFG" "d['mcp_servers']['chrome-devtools']['args'][0]")"
eq "an empty env table is omitted" "False" \
  "$(tomlq "$CFG" "'env' in d['mcp_servers']['chrome-devtools']")"
eq "demo-env env table"        "test" "$(tomlq "$CFG" "d['mcp_servers']['demo-env']['env']['API_MODE']")"
eq "http Bearer -> bearer_token_env_var" "DEMO_TOKEN" \
  "$(tomlq "$CFG" "d['mcp_servers']['demo-http']['bearer_token_env_var']")"
eq "http Authorization header dropped" "False" \
  "$(tomlq "$CFG" "'Authorization' in d['mcp_servers']['demo-http'].get('http_headers', {})")"
eq "other http headers kept"   "1"    "$(tomlq "$CFG" "d['mcp_servers']['demo-http']['http_headers']['X-Extra']")"
eq "sse falls back to a url"   "https://example.invalid/sse" \
  "$(tomlq "$CFG" "d['mcp_servers']['demo-sse']['url']")"
eq "unknown transport skipped" "False" "$(tomlq "$CFG" "'demo-weird' in d['mcp_servers']")"

echo "== dsh mcp_servers =="
PATCH="$WT/.dsh/profile.patch.yml"
ok "chrome-devtools project args reach DSH" \
  grep -Fq 'args: ["chrome-devtools-mcp@latest", "--headless"]' "$PATCH"
ok "demo-env literal and env reference reach DSH" python3 -c '
import sys
t = open(sys.argv[1], encoding="utf-8").read()
assert "API_MODE: \"test\"" in t
assert "TOKEN: !!js process.env.DEMO_TOKEN" in t
' "$PATCH"
ok "http Bearer becomes a JS expression" \
  grep -Fq "Authorization: !!js '\"Bearer \" + (process.env.DEMO_TOKEN ?? \"\")'" "$PATCH"
ok "other http headers kept" grep -Fq 'X-Extra: "1"' "$PATCH"
ok "sse maps to streamable-http" python3 -c '
import re, sys
t = open(sys.argv[1], encoding="utf-8").read()
assert re.search(r"agentcfg-mcp-demo-sse.*?transport: streamable-http", t, re.S)
' "$PATCH"
ok "unknown transport skipped"  bash -c '! grep -q "agentcfg-mcp-demo-weird" "$1"' _ "$PATCH"
ok "the user-level server still reaches DSH" grep -qx '    - id: agentcfg-mcp-user-only' "$PATCH"
ok "installer warns about sse"        grep -q 'sse' "$TMP/install-mcp.log"
ok "installer warns about unknown transport" grep -q 'unknown transport' "$TMP/install-mcp.log"

echo "== dsh launcher =="
if command -v dsh >/dev/null 2>&1 && [ -d "$REAL_HOME/.dsh/profiles/web" ]; then
  mkdir -p "$TMP/dshhome/profiles"
  cp -a "$REAL_HOME/.dsh/profiles/web" "$TMP/dshhome/profiles/"
  (
    cd "$WT" || exit 1
    env HOME="$FAKEHOME_RO" DSH_HOME="$TMP/dshhome" bash scripts/dsh --dump-config
  ) > "$TMP/dsh-dump.yml" 2> "$TMP/dsh-dump.err"
  eq "scripts/dsh --dump-config exits 0" 0 "$?"
  ok "…and composes the role tool"    grep -q 'agentcfg-tool-subagent-role' "$TMP/dsh-dump.yml"
  ok "…and the MCP rows"              grep -q 'agentcfg-mcp-chrome-devtools' "$TMP/dsh-dump.yml"
  ok "…with no unmatched-patch warning" \
    bash -c '! grep -q "patch: .*not found" "$1"' _ "$TMP/dsh-dump.err"
else
  echo "    (skipped: dsh or ~/.dsh/profiles/web is unavailable)"
fi

echo "== generator string escaping =="
# Both branches of toml_string must round-trip through a real TOML parser: the literal `'''…'''`
# form, and the JSON-escaped fallback for bodies that contain `'''` or end in an apostrophe.
ESC="$(python3 - "$WT/scripts/gen-codex-config.py" <<'PY'
import importlib.util, tomllib, sys
spec = importlib.util.spec_from_file_location("g", sys.argv[1])
g = importlib.util.module_from_spec(spec); spec.loader.exec_module(g)
q = chr(39)
cases = ["plain\nbody\n", "tab\there\n", "em dash — here\n", "a\n" + q * 3 + "b\n", "ends\nin" + q]
print("literal" if g.toml_string(cases[0]).startswith(q * 3) else "basic")
print("basic" if not g.toml_string(cases[3]).startswith(q * 3) else "literal")
print(all(tomllib.loads("k = " + g.toml_string(c))["k"] == c for c in cases))
PY
)"
eq "a normal body uses a TOML literal string"    "literal" "$(sed -n 1p <<< "$ESC")"
eq "a body containing ''' falls back to escaped" "basic"   "$(sed -n 2p <<< "$ESC")"
eq "every form round-trips through tomllib"      "True"    "$(sed -n 3p <<< "$ESC")"

GENERR="$TMP/gen.err"
python3 "$WT/scripts/gen-codex-config.py" "$WT" "$MAIN" > /dev/null 2> "$GENERR"
ok "generator warns about \${VAR}"          grep -q 'does not expand' "$GENERR"
ok "generator warns about sse"              grep -q 'sse' "$GENERR"
ok "generator warns about unknown type"     grep -q 'unknown transport' "$GENERR"

echo "== codex hook =="
HOOKS="$WT/.codex/hooks.json"
eq "Codex keeps the absolute orchestration guard command" "$ORCHESTRATION_GUARD" \
  "$(jq -r '[.hooks.PreToolUse[].hooks[] | select(.command | contains("agent_guard.py"))][0].command' "$HOOKS")"
eq "hooks.json has exactly one guard entry" 1 \
  "$(jq '[.hooks.PreToolUse[].hooks[] | select(.command | test("claude-guard-bash"))] | length' "$HOOKS")"
eq "hooks.json matcher" "^Bash$" \
  "$(jq -r '[.hooks.PreToolUse[] | select(.hooks[].command | test("claude-guard-bash"))][0].matcher' "$HOOKS")"
eq "hooks.json command resolves the repo root at hook time" \
  '"$(git rev-parse --show-toplevel)"/scripts/claude-guard-bash.sh' \
  "$(jq -r '[.hooks.PreToolUse[].hooks[] | select(.command | test("claude-guard-bash"))][0].command' "$HOOKS")"

echo "== idempotency =="
snapshot() { (
  cd "$1" || exit 1
  find .claude .agents .codex .dsh .mcp.json -printf '%p %y %l\n' 2>/dev/null | LC_ALL=C sort
  find .claude .agents .codex .dsh .mcp.json -type f -printf '%p\n' 2>/dev/null | LC_ALL=C sort \
    | xargs -r sha256sum
  if [ -f AGENTS.override.md ]; then sha256sum AGENTS.override.md; fi
) }
snapshot "$WT" > "$TMP/snap1"
env HOME="$FAKEHOME_RO" bash "$WT/scripts/install-agent-config.sh" > "$TMP/install2.log" 2>&1
eq "second run exits 0" 0 "$?"
snapshot "$WT" > "$TMP/snap2"
if diff -u "$TMP/snap1" "$TMP/snap2" > "$TMP/snap.diff"; then
  pass=$((pass+1))
else
  fail=$((fail+1)); printf 'FAIL  second install changed the tree:\n' >&2; sed -n '1,40p' "$TMP/snap.diff" >&2
fi

echo "== zero-byte settings and hooks files =="
# `jq '.x = $v'` on a ZERO-BYTE file runs the filter zero times, prints nothing and exits 0, so a
# `-f` existence test plus tmp+mv silently truncates the file and drops the key.
git -C "$MAIN" worktree add --detach "$WT3" HEAD >/dev/null 2>&1 || die "git worktree add wt3"
cp -a "$REPO/scripts/." "$WT3/scripts/" || die "copy scripts"
mkdir -p "$WT3/.claude" "$WT3/.codex"
: > "$WT3/.claude/settings.json"
: > "$WT3/.claude/settings.local.json"
: > "$WT3/.codex/hooks.json"
env HOME="$FAKEHOME_RO" bash "$WT3/scripts/install-agent-config.sh" > "$TMP/empty.log" 2>&1
eq "install over zero-byte JSON exits 0" 0 "$?"
eq "0-byte settings.local.json still gets autoMemoryDirectory" "$MEMORY" \
  "$(jq -r '.autoMemoryDirectory' "$WT3/.claude/settings.local.json" 2>/dev/null)"
eq "0-byte settings.json still gets exactly one guard hook" 1 \
  "$(jq '[.hooks.PreToolUse[].hooks[] | select(.command | test("claude-guard-bash"))] | length' \
      "$WT3/.claude/settings.json" 2>/dev/null)"
eq "0-byte .codex/hooks.json still gets exactly one guard hook" 1 \
  "$(jq '[.hooks.PreToolUse[].hooks[] | select(.command | test("claude-guard-bash"))] | length' \
      "$WT3/.codex/hooks.json" 2>/dev/null)"

echo "== preflight: a stray .codex FILE =="
git -C "$MAIN" worktree add --detach "$WT2" HEAD >/dev/null 2>&1 || die "git worktree add wt2"
cp -a "$REPO/scripts/." "$WT2/scripts/" || die "copy scripts"
: > "$WT2/.codex"
env HOME="$FAKEHOME_RO" bash "$WT2/scripts/install-agent-config.sh" > "$TMP/pre.log" 2>&1
eq "installer refuses a non-directory .codex" 1 "$?"
ok "…and says why" grep -q 'stray file' "$TMP/pre.log"
rm -f "$WT2/.codex"
: > "$WT2/.dsh"
env HOME="$FAKEHOME_RO" bash "$WT2/scripts/install-agent-config.sh" > "$TMP/pre-dsh.log" 2>&1
eq "installer refuses a non-directory .dsh" 1 "$?"
ok "…and says why" grep -q 'stray file' "$TMP/pre-dsh.log"

echo "== --user (hermetic: fake HOME + stub codex) =="
FAKEHOME="$TMP/home"
mkdir -p "$FAKEHOME/.claude/skills/user-skill" "$FAKEHOME/.claude/agents" "$FAKEHOME/.codex" "$TMP/bin"
printf '# user rules\n' > "$FAKEHOME/.claude/CLAUDE.md"
printf -- '---\nname: user-skill\ndescription: A user skill.\n---\n' \
  > "$FAKEHOME/.claude/skills/user-skill/SKILL.md"
printf -- '---\nname: user-agent\ndescription: A user agent.\n---\n\n# User agent\n' \
  > "$FAKEHOME/.claude/agents/user-agent.md"
cat > "$FAKEHOME/.claude.json" <<'JSON'
{"mcpServers": {
  "chrome-devtools": {"type":"stdio","command":"npx","args":["chrome-devtools-mcp@latest","--headless"],"env":{"A":"b"}},
  "already-there": {"type":"stdio","command":"node","args":["x.js"]},
  "remote-thing": {"type":"http","url":"https://example.invalid/mcp"}
}}
JSON
printf '[mcp_servers.already-there]\ncommand = "node"\n' > "$FAKEHOME/.codex/config.toml"
cat > "$TMP/bin/codex" <<'SH'
#!/usr/bin/env bash
printf '%s\n' "$*" >> "$CODEX_STUB_LOG"
SH
chmod +x "$TMP/bin/codex"
STUB_LOG="$TMP/codex-argv.log"
: > "$STUB_LOG"
env HOME="$FAKEHOME" CODEX_STUB_LOG="$STUB_LOG" PATH="$TMP/bin:$PATH" \
  bash "$WT/scripts/install-agent-config.sh" --user > "$TMP/user.log" 2>&1
eq "--user run exits 0" 0 "$?"
eq "~/.codex/AGENTS.md -> ~/.claude/CLAUDE.md" "$FAKEHOME/.claude/CLAUDE.md" \
  "$(readlink "$FAKEHOME/.codex/AGENTS.md")"
eq "~/.agents/AGENTS.md -> ~/.claude/CLAUDE.md" "$FAKEHOME/.claude/CLAUDE.md" \
  "$(readlink "$FAKEHOME/.agents/AGENTS.md")"
eq "~/.agents/skills -> ~/.claude/skills" "$FAKEHOME/.claude/skills" \
  "$(readlink "$FAKEHOME/.agents/skills")"
ok "the --user run picked up the user MCP server" \
  grep -qx '    - id: agentcfg-mcp-chrome-devtools' "$WT/.dsh/profile.patch.yml"
ok "the --user run picked up the user agent" \
  grep -qx '    - id: agentcfg-preset-user-agent' "$WT/.dsh/profile.patch.yml"
eq "stub codex was called once per missing server" 2 "$(wc -l < "$STUB_LOG")"
ok "stdio server added with --env and a -- separator" \
  grep -qxF 'mcp add chrome-devtools --env A=b -- npx chrome-devtools-mcp@latest --headless' "$STUB_LOG"
ok "http server added with --url" \
  grep -qxF 'mcp add remote-thing --url https://example.invalid/mcp' "$STUB_LOG"
ok "a server already in ~/.codex/config.toml is not re-added" \
  bash -c '! grep -q "already-there" "$1"' _ "$STUB_LOG"
eq "~/.gemini/config/AGENTS.md -> ~/.claude/CLAUDE.md" "$FAKEHOME/.claude/CLAUDE.md" \
  "$(readlink "$FAKEHOME/.gemini/config/AGENTS.md")"
ok "~/.gemini/config/mcp_config.json has chrome-devtools" \
  jq -e '.mcpServers["chrome-devtools"].command == "npx" and (.mcpServers["chrome-devtools"] | has("type") | not)' \
  "$FAKEHOME/.gemini/config/mcp_config.json"
ok "~/.gemini/config/mcp_config.json has remote-thing" \
  jq -e '.mcpServers["remote-thing"].url == "https://example.invalid/mcp"' \
  "$FAKEHOME/.gemini/config/mcp_config.json"

echo "== private companion (hermetic: a scratch repo with its own private/) =="
# Everything here runs in a scratch repository under $TMP, never against this checkout's real
# private/ companion: a main checkout first without private/, then with one, then a linked worktree.
MINI="$TMP/mini-repo"
git init -q -b main "$MINI"
git -C "$MINI" config user.email t@example.com
git -C "$MINI" config user.name t
git -C "$MINI" config commit.gpgsign false
git -C "$MINI" remote add origin git@github.com:example/mini-repo.git
mkdir -p "$MINI/agents" "$MINI/skills/pub-skill"
cp -a "$WT/scripts" "$MINI/scripts"
rm -f "$MINI/scripts/install-with-extra-skills.sh"
cp "$REPO/.gitignore" "$MINI/.gitignore"   # the working-tree copy, like scripts/
printf '# Public rules\n\n@private/AGENTS.md\n@unrelated.md\n' > "$MINI/AGENTS.md"
printf -- '---\nname: pub-role\ndescription: A public agent.\n---\n\n# Public role\n' > "$MINI/agents/pub-role.md"
printf -- '---\nname: pub-skill\ndescription: stub\n---\n' > "$MINI/skills/pub-skill/SKILL.md"
git -C "$MINI" add -A && git -C "$MINI" commit -qm init

env HOME="$FAKEHOME_RO" bash "$MINI/scripts/install-agent-config.sh" > "$TMP/mini-fresh.log" 2>&1
eq "a fresh clone without private/ installs" 0 "$?"
ok "…and prints the clone hint, named from origin" \
  grep -qF 'git clone git@github.com:tfoxy/mini-repo-internal.git private' "$TMP/mini-fresh.log"
ok "…and makes no private link"  test ! -e "$MINI/private"
ok "…and no root overlay link"    test ! -L "$MINI/.codex-orchestration.toml"
ok "…and no AGENTS override"      test ! -e "$MINI/AGENTS.override.md"
ok "the public agent is linked"   test -e "$MINI/.claude/agents/pub-role.md"

OVERRIDE="$MINI/AGENTS.override.md"
AUTHORED="$TMP/authored-override.md"
AUTHORED_WARNING='AGENTS.override.md is not generated; leaving it (Codex will not see private rules)'
printf '# Local rules\n\n<!-- generated by scripts/gen-agents-override.sh from AGENTS.md, private/AGENTS.md; do not edit; re-run the installer after editing a source. -->\n' > "$AUTHORED"
cp "$AUTHORED" "$OVERRIDE"
bash "$MINI/scripts/gen-agents-override.sh" "$MINI" "$MINI" 2> "$TMP/mini-authored.log"
eq "a public checkout with an authored override exits 0" 0 "$?"
ok "public checkout: the authored override survives" cmp -s "$AUTHORED" "$OVERRIDE"
eq "public checkout: the generator emits one warning" "$AUTHORED_WARNING" "$(cat "$TMP/mini-authored.log")"

mkdir -p "$MINI/private/agents" "$MINI/private/skills/priv-skill" "$MINI/private/skills/pub-skill"
printf -- '---\nname: priv-role\ndescription: A private agent.\n---\n\n# Private role\n\nSee [x](../docs/x.md).\n' \
  > "$MINI/private/agents/priv-role.md"
printf -- '---\nname: pub-role\ndescription: A shadow.\n---\n\n# Shadow role\n' > "$MINI/private/agents/pub-role.md"
printf -- '---\nname: priv-skill\ndescription: stub\n---\n' > "$MINI/private/skills/priv-skill/SKILL.md"
printf -- '---\nname: pub-skill\ndescription: shadow\n---\n' > "$MINI/private/skills/pub-skill/SKILL.md"
printf '[gate]\n' > "$MINI/private/.codex-orchestration.toml"
printf '# Private rules\n\n@~/repo/agent-rules/sts2-family.md\n@.shared/sts2-family.md\n' > "$MINI/private/AGENTS.md"
bash "$MINI/scripts/gen-agents-override.sh" "$MINI" "$MINI" 2> "$TMP/mini-authored.log"
eq "a private checkout with an authored override exits 0" 0 "$?"
ok "private checkout: the authored override survives" cmp -s "$AUTHORED" "$OVERRIDE"
eq "private checkout: the generator emits one warning" "$AUTHORED_WARNING" "$(cat "$TMP/mini-authored.log")"
rm -f "$OVERRIDE"
env HOME="$FAKEHOME_RO" bash "$MINI/scripts/install-agent-config.sh" > "$TMP/mini-main.log" 2>&1
eq "main checkout with private/ installs" 0 "$?"
ok "main: override has a generated header" \
  grep -qF 'generated by scripts/gen-agents-override.sh from AGENTS.md, private/AGENTS.md' "$OVERRIDE"
eq "main: private-only override lists both sources in order" \
  $'<!-- source: AGENTS.md -->\n<!-- source: private/AGENTS.md -->' \
  "$(grep '^<!-- source:' "$OVERRIDE")"
ok "main: override includes the public rules" grep -qxF '# Public rules' "$OVERRIDE"
ok "main: override includes the private rules" grep -qxF '# Private rules' "$OVERRIDE"
eq "main: override retains imports whose sources were not included" \
  $'@unrelated.md\n@~/repo/agent-rules/sts2-family.md\n@.shared/sts2-family.md' "$(grep '^@' "$OVERRIDE")"
ok "main: the override is ignored by git" git -C "$MINI" check-ignore -q AGENTS.override.md
eq "main: Codex project document limit is 64 KiB" 65536 \
  "$(tomlq "$MINI/.codex/config.toml" "d.get('project_doc_max_bytes')")"
ok "main: private agent linked into .claude/agents"  test -e "$MINI/.claude/agents/priv-role.md"
eq "main: …through private/agents" "../../private/agents/priv-role.md" "$(readlink "$MINI/.claude/agents/priv-role.md")"
eq "main: a public agent wins over a private one of its name" "../../agents/pub-role.md" \
  "$(readlink "$MINI/.claude/agents/pub-role.md")"
ok "main: …and the installer says so" grep -q 'skipped private/agents/pub-role.md' "$TMP/mini-main.log"
ok "main: private skill linked into .claude/skills"  test -e "$MINI/.claude/skills/priv-skill/SKILL.md"
ok "main: private skill linked into .agents/skills"  test -e "$MINI/.agents/skills/priv-skill/SKILL.md"
eq "main: a public skill wins over a private one" "../../skills/pub-skill" "$(readlink "$MINI/.agents/skills/pub-skill")"
eq "main: root overlay link" "private/.codex-orchestration.toml" "$(readlink "$MINI/.codex-orchestration.toml")"
ok "main: private agent reaches Codex"  test -f "$MINI/.codex/agents/priv-role.toml"
ok "main: …with links rebased onto private/" grep -qF '](private/docs/x.md)' "$MINI/.codex/agents/priv-role.toml"
ok "main: …and the public agent is not shadowed" grep -q '# Public role' "$MINI/.codex/agents/pub-role.toml"
ok "main: private agent reaches DSH"   grep -qx '    - id: agentcfg-preset-priv-role' "$MINI/.dsh/profile.patch.yml"
ok "main: private agent reaches .agents/agents" test -f "$MINI/.agents/agents/priv-role.md"
ok "main: …with links rebased onto private/" grep -qF '](private/docs/x.md)' "$MINI/.agents/agents/priv-role.md"
ok "main: private rules reach .agents/rules" grep -qxF '# Private rules' "$MINI/.agents/rules/private-agents.md"
ok "main: the private dir and overlay stay untracked" \
  test -z "$(git -C "$MINI" status --porcelain --ignored=no -- private .codex-orchestration.toml)"

mkdir "$TMP/agent-rules"
SHARED="$TMP/agent-rules/sts2-family.md"
SHARED_COPY="$MINI/private/.shared/sts2-family.md"
printf '# Shared rules\n' > "$SHARED"
MINIWT="$MINI/.worktrees/wt"
git -C "$MINI" worktree add -q --detach "$MINIWT" HEAD >/dev/null 2>&1 || die "git worktree add mini"
env HOME="$FAKEHOME_RO" bash "$MINIWT/scripts/install-agent-config.sh" > "$TMP/mini-wt.log" 2>&1
eq "worktree install exits 0" 0 "$?"
ok "worktree: private is a link"              test -L "$MINIWT/private"
eq "worktree: …to the main checkout's private/" "$MINI/private" "$(readlink "$MINIWT/private")"
ok "worktree: private agent resolves"         test -e "$MINIWT/.claude/agents/priv-role.md"
ok "worktree: private skill resolves"         test -e "$MINIWT/.agents/skills/priv-skill/SKILL.md"
ok "worktree: root overlay resolves"          test -f "$MINIWT/.codex-orchestration.toml"
ok "worktree: the private link is ignored by git" \
  test -z "$(git -C "$MINIWT" status --porcelain -- private .codex-orchestration.toml)"
eq "worktree: Codex may write the private companion" "True" \
  "$(tomlq "$MINIWT/.codex/config.toml" "'$MINI/private' in d['sandbox_workspace_write']['writable_roots']")"
eq "worktree: override finds the shared rules next to the main checkout" \
  $'<!-- source: AGENTS.md -->\n<!-- source: private/AGENTS.md -->\n<!-- source: ../agent-rules/sts2-family.md -->' \
  "$(grep '^<!-- source:' "$MINIWT/AGENTS.override.md")"
ok "worktree: override includes the shared rules" grep -qxF '# Shared rules' "$MINIWT/AGENTS.override.md"
ok "worktree: .agents/rules/sts2-family.md includes the shared rules" \
  grep -qxF '# Shared rules' "$MINIWT/.agents/rules/sts2-family.md"
ok "worktree: .agents/rules/private-agents.md drops concatenated imports" \
  bash -c '! grep -q "^@" "$1"' _ "$MINIWT/.agents/rules/private-agents.md"
eq "worktree: override drops the concatenated imports" '@unrelated.md' \
  "$(grep '^@' "$MINIWT/AGENTS.override.md")"
ok "worktree: shared rules are copied into the main checkout's companion" cmp -s "$SHARED" "$SHARED_COPY"
ok "worktree: the shared copy is a regular file" test -f "$SHARED_COPY"
ok "worktree: the shared copy is not a symlink" test ! -L "$SHARED_COPY"

snapshot "$MINIWT" > "$TMP/mini-snap1"; readlink "$MINIWT/private" >> "$TMP/mini-snap1"
env HOME="$FAKEHOME_RO" bash "$MINIWT/scripts/install-agent-config.sh" > /dev/null 2>&1
snapshot "$MINIWT" > "$TMP/mini-snap2"; readlink "$MINIWT/private" >> "$TMP/mini-snap2"
ok "worktree: a second run changes nothing" diff -q "$TMP/mini-snap1" "$TMP/mini-snap2"

printf '# Updated shared rules\n' > "$SHARED"
env HOME="$FAKEHOME_RO" bash "$MINI/scripts/install-agent-config.sh" > /dev/null 2>&1
eq "main: install after the shared source changes exits 0" 0 "$?"
ok "main: install refreshes the shared copy" cmp -s "$SHARED" "$SHARED_COPY"
mv "$SHARED_COPY" "$TMP/shared-sentinel.md"
ln -s "$TMP/shared-sentinel.md" "$SHARED_COPY"
env HOME="$FAKEHOME_RO" bash "$MINI/scripts/install-agent-config.sh" > /dev/null 2>&1
eq "main: install over a symlink at the shared copy exits 0" 0 "$?"
ok "main: the installer replaces the symlink with a regular file" test ! -L "$SHARED_COPY"
ok "main: the installer preserves the former symlink target" cmp -s "$SHARED" "$TMP/shared-sentinel.md"
mv "$SHARED" "$TMP/shared-away.md"
bash "$MINIWT/scripts/gen-agents-override.sh" "$MINIWT" "$MINI"
eq "worktree: fallback generation exits 0" 0 "$?"
ok "worktree: fallback override names the in-repo copy" \
  grep -qxF '<!-- source: private/.shared/sts2-family.md -->' "$MINIWT/AGENTS.override.md"
ok "worktree: fallback override includes the copied rules" \
  grep -qxF '# Updated shared rules' "$MINIWT/AGENTS.override.md"
eq "worktree: fallback override drops the concatenated imports" '@unrelated.md' \
  "$(grep '^@' "$MINIWT/AGENTS.override.md")"
env HOME="$FAKEHOME_RO" bash "$MINI/scripts/install-agent-config.sh" > /dev/null 2>&1
eq "main: install without the shared source exits 0" 0 "$?"
ok "main: install retains the copy when the shared source is absent" \
  cmp -s "$TMP/shared-away.md" "$SHARED_COPY"
mv "$TMP/shared-away.md" "$SHARED"

head -c 61440 /dev/zero | tr '\0' x >> "$SHARED"
bash "$MINIWT/scripts/gen-agents-override.sh" "$MINIWT" "$MINI" 2> "$TMP/mini-oversize.log"
eq "oversized override still generates" 0 "$?"
ok "oversized override warns on stderr" grep -qF 'exceeds 60 KiB' "$TMP/mini-oversize.log"
printf '# Shared rules\n' > "$SHARED"

ln -sfn /nonexistent/private "$MINIWT/private"
env HOME="$FAKEHOME_RO" bash "$MINIWT/scripts/install-agent-config.sh" > /dev/null 2>&1
eq "worktree: a wrong private link is repaired" "$MINI/private" "$(readlink "$MINIWT/private")"

rm "$MINIWT/private" "$MINIWT/.codex-orchestration.toml"
mkdir "$MINIWT/private"; printf 'mine\n' > "$MINIWT/private/MARKER"
printf 'real\n' > "$MINIWT/.codex-orchestration.toml"
env HOME="$FAKEHOME_RO" bash "$MINIWT/scripts/install-agent-config.sh" > "$TMP/mini-real.log" 2>&1
eq "worktree: install over a real private/ exits 0" 0 "$?"
ok "worktree: a real private/ is never replaced" test -f "$MINIWT/private/MARKER"
ok "worktree: …and the installer says so" grep -q 'private is a real directory here' "$TMP/mini-real.log"
eq "worktree: a real root file is never replaced" "real" "$(cat "$MINIWT/.codex-orchestration.toml")"
rm -rf "$MINIWT/private" "$MINIWT/.codex-orchestration.toml"

# Without the companion, shared rules still produce an override.
mv "$MINI/private" "$TMP/mini-private-away"
env HOME="$FAKEHOME_RO" bash "$MINIWT/scripts/install-agent-config.sh" > /dev/null 2>&1
eq "worktree: shared-only override lists both sources in order" \
  $'<!-- source: AGENTS.md -->\n<!-- source: ../agent-rules/sts2-family.md -->' \
  "$(grep '^<!-- source:' "$MINIWT/AGENTS.override.md")"

# Removing the last optional source clears the stale override.
rm "$SHARED"
env HOME="$FAKEHOME_RO" bash "$MINIWT/scripts/install-agent-config.sh" > /dev/null 2>&1
env HOME="$FAKEHOME_RO" bash "$MINI/scripts/install-agent-config.sh" > "$TMP/mini-gone.log" 2>&1
eq "main: install after private/ went away exits 0" 0 "$?"
ok "main: the dangling private agent link is pruned" test ! -L "$MINI/.claude/agents/priv-role.md"
ok "main: the dangling root overlay link is removed" test ! -L "$MINI/.codex-orchestration.toml"
ok "main: its Codex agent is removed"                test ! -e "$MINI/.codex/agents/priv-role.toml"
ok "main: its .agents agent is removed"              test ! -e "$MINI/.agents/agents/priv-role.md"
ok "main: stale .agents/rules are removed"           test ! -e "$MINI/.agents/rules/private-agents.md"
ok "worktree: stale .agents/rules/sts2-family removed" test ! -e "$MINIWT/.agents/rules/sts2-family.md"
ok "main: the public agent is still linked"          test -e "$MINI/.claude/agents/pub-role.md"
ok "worktree: no dangling private link is left"      test ! -L "$MINIWT/private"
ok "main: the stale override is removed"             test ! -e "$OVERRIDE"
ok "worktree: the stale override is removed"         test ! -e "$MINIWT/AGENTS.override.md"
git -C "$MINI" worktree remove --force "$MINIWT" >/dev/null 2>&1

echo
if [ "$fail" -eq 0 ]; then
  echo "install self-test: $pass checks passed, 0 failures"
else
  echo "install self-test: $pass passed, $fail FAILED" >&2
  exit 1
fi
