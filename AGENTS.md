# Agent Rules And Project Guidelines

Slay the Spire 2 Couch Co-op turns phones and browsers into local-multiplayer clients for the game. These rules
apply to every contributor, human or agent. `CLAUDE.md` is a symlink to this file.

## Start Here

- Run **`scripts/install-agent-config.sh`** in a fresh clone and in **every new worktree**. It installs the git hooks
  (`core.hooksPath`), wires agent harness config into the gitignored `.claude/`, `.agents/`, `.codex/` and `.dsh/`
  directories, and registers the PreToolUse guard (`scripts/claude-guard-bash.sh`, self-tested by
  `scripts/test-claude-guard.sh`).
- Setup and build: [docs/configuration.md](docs/configuration.md). Architecture:
  [docs/architecture.md](docs/architecture.md). Commits and releases:
  [docs/commit-and-release.md](docs/commit-and-release.md). Contributing: [CONTRIBUTING.md](CONTRIBUTING.md).
- **Maintainers** with the private companion at `private/` also follow `private/AGENTS.md`. Claude Code imports it
  through the last line of this file; for Codex, the installer generates a gitignored `AGENTS.override.md` that
  carries both.

## Commits

Full rules, and the release runbook, in [docs/commit-and-release.md](docs/commit-and-release.md).

- **Commit your finished work.** Don't leave it uncommitted or ask whether to.
- Do not push or create tags without an explicit request. The one exception is the pushes a documented
  remote-validation workflow needs (its temporary validation refs and workflow staging), never main, release
  branches or tags.
- On `main`, `scripts/githooks/commit-msg` enforces the format. **Feature branches are unchecked**, so commit as
  freely as you like on a branch; `main` gets one squash commit per change.

  ```
  type(scope)!: imperative subject, <=72 chars, no trailing period

  Body: what changed and why, wrapped at <=100. Optional.

  Changelog: one sentence a player would read — feat/fix/perf only, or `none`
  ```

- Types: `feat fix perf refactor docs test build ci chore`. Only the first three need a `Changelog:` trailer, and
  internal work is almost always one of the other six. Retiring a flag or an experiment is `refactor`, not
  `cleanup`.

## Verify What You Touched

Run the suite(s) covering the files you changed; full suites run once before a change lands. Three facts about
them are counter-intuitive:

- **`npm run build` DEPLOYS.** Its Vite `outDir` is the installed mod's `frontend/` dir, so building in a branch
  overwrites the live install with unmerged code (set `COUCHCOOP_FRONTEND_OUT_DIR` to build elsewhere). The
  frontend gate is `npx vue-tsc --noEmit && npx vitest run`.
- **`dotnet test` is a silent no-op** on the C# suites: they are custom `Exe` runners.
  - `CouchCoop.MirrorProtocol.Tests` dispatches in `Program.cs`.
  - `CouchCoop.Mod.Tests` dispatches in its `Program.cs` too, as `if (args is ["<group>", ..])` branches. With no
    group it runs every suite, carries on past a failing one, and exits 1 with the failed suites listed.
  - Run a group with `dotnet run --project tests/CouchCoop.Mod.Tests -- <group>` (and
    `dotnet run --project tests/CouchCoop.MirrorProtocol.Tests`).
- **`npm ci` empties a linked `node_modules`.** Worktrees link `frontend/node_modules` to the main checkout's, and
  npm clears the folder behind the link. Remove the link first (`rm frontend/node_modules`). `npm install` is safe.
- **Heavy scripts may queue** through `scripts/heavy.sh`. Exit 75 is a queue timeout, not a failure: retry.

Automated runs of the game use Godot `--headless` or a private headless compositor, never a window on someone's
desktop.

## Who Owns What

| Repo | Owns |
| --- | --- |
| this repo | co-op rules, the browser client protocol and DTOs, URL layout, the hosted frontend, per-viewer state, seats and lobby, scene observation, browser input |
| `../spirectl` | reusable STS2 tooling with a consumer today: runtime inspection and semantic actions for the CLI and QA bridge, asset extraction, fixtures and scenarios, render snapshots, screenshots and diffs, diagnostics, the game-API lane table and the runtime hook substrate |
| `../godot-scenewire` | the stream renderer: engine capture, the render-stream wire, receivers, the browser stream client and its input |
| `../godot-scene-web` | the generic Godot scene → web renderer: layout, DOM/CSS, canvas and effects |

- **Reuse is earned.** Code moves to spirectl when a second consumer exists, not before. Named exception:
  geoclip (cheap animated Spines without the Spine library) stays in spirectl as a tool in the making, until its
  first spirectl consumer lands.
- **Support the CLI or QA bridge also needs belongs in `../spirectl`.** Do not add CouchCoop-local asset
  extraction, encounter fixture, render, screenshot or diff shims.
- **Support only CouchCoop needs starts here.** It uses typed access with the game-lane split like the rest of
  the mod. Its Harmony targets and any by-name reads go through the existing gates (`beta-targets`,
  `code verify-references`). Do not add unused lanes to the embedded copy.
- **Fix a rendering or appearance bug in the renderer that draws it**: godot-scene-web for the game scene,
  godot-scenewire for the stream, spirectl for its presentation package.
  - Never patch it here with CSS or code that targets their `data-godot-*` / `.godot-scene-*` DOM. A local
    override hides the bug here while every other consumer stays broken.
  - Repo-local CSS is only for CouchCoop's own chrome (the join/lobby SPA shell, letterboxing).
- **The three siblings are aliased to TypeScript source, not built packages.** `frontend/vite.config.ts` maps
  `@spirectl/presentation*`, `@scenewire/*` and `@godot-scene-web/*` straight at their `src/`.
  - A sibling fix is live here immediately, and a sibling left on a branch silently changes what every other
    dev server and vitest run uses.
  - Leave all three on clean `main`. To exercise a sibling branch, point couch at the sibling **worktree**
    (`COUCHCOOP_SCENEWIRE_ROOT`, `COUCHCOOP_SCENE_WEB_ROOT`, or a scratch Vite `--config`).

## Rules That Need Judgment

- **The browser makes gameplay happen through REAL INPUT, not through spirectl semantic actions.**
  - A viewer's tap becomes the same hover / press / release / key events a player at the keyboard produces,
    replayed at a resolved coordinate, and the game's own widget decides what that means.
  - Do **not** reach for a semantic action (`claim-reward`, `select-card`, `buy-*`, …) to commit a player's
    choice. It re-implements the game's commit path, and a re-implementation drifts: a refused potion reward
    was once destroyed because the bridge retired a row the game had declined.
  - **Any use of a semantic action needs the maintainer's explicit go-ahead for that specific case.** Ask; do
    not adopt one because it is the shorter path.
  - Read-only spirectl surfaces (state, scene stream, screenshots, inspection) are unaffected.
- **No polling: find the hook.** Do not add a timer, a loop, a repeated read or a "cheap fact" check to learn
  that something in the game changed.
  - Find the game's own signal (an event, a screen change, a typed Harmony postfix on the method that changes
    the fact) and act on it, deferring any game read out of the signal callback by one frame.
  - If no hook resolves, stop and report what you looked for; do not fall back to a poll.
  - Polling is allowed only where the maintainer has explicitly allowed it for that case.
  - A poll that already exists in code you touch stays as it is and is listed in your report; do not extend it
    or copy its pattern.
- Prefer stable ids over index-first action contracts.
- Keep the frontend a single-screen SPA.

## Enforced By Validators

`scripts/validate.sh` runs these; if one blocks you, change the code, not the validator.

- C# JSON uses `System.Text.Json`; no Newtonsoft (`validate-csharp-scaffold.sh`).
- The hosted browser server is a raw `TcpListener`; no HttpListener, Kestrel or ASP.NET
  (`validate-forbidden-patterns.sh`).
- No Vue Router (`validate-frontend-static.sh`).
- The shipped mod must not need the `sts2` CLI (`validate-no-sts2-cli-runtime.sh`).
- No committed assets, DLLs, build output or developer home paths (`validate-artifacts.sh`,
  `validate-forbidden-patterns.sh`).
- STS2 and Godot assemblies resolve from `game.assembliesDir` in `sts2.local.yaml` (or `STS2_ASSEMBLIES_DIR`),
  never inferred from `game.path`. Generated machine-specific props stay under ignored paths such as `.sts2/`
  ([docs/configuration.md](docs/configuration.md)).

## Artifact Policy

Do not commit official STS2 assets, generated `__sts2_assets__`, screenshots, copied game DLLs, build output, or
`dist/` output. Do not add hard-coded user-specific absolute filesystem paths to committed code, scripts,
configuration or documentation, including as environment-variable defaults. Treat personal assets as local
state: copy or modify them only when explicitly asked, and never automate replenishing them from a personal path.

### Game internals in committed files

Do not commit **game code**: transcribed game source, quoted method bodies, private field/method names, or
captured payloads that carry them. Do not commit a *narrative* reconstruction of how the game works internally
either: a comment that walks through a game class's logic is the same disclosure as pasting it. That material
belongs in the git-ignored, per-checkout `.sts2/research/` (start at its `INDEX.md`; a worktree has its own empty
one, so use the real checkout path). A committed pointer may say where to look and what is there, nothing more.

**Resource paths and node names ARE allowed where the mod genuinely needs them to work.** A mod that may not name
a single `res://` path or scene node cannot be written at all: addressing the game's content is the whole job. The
committed precedent is `../spirectl/bridge-mod/src/Spirectl.Sts2/Data/base-game-encounter-visual-packages.json`,
which maps encounters to their backgrounds, spines and slots: game resource paths, no game code. So a producer
fold keyed by scene path, an asset key, or a node name a hook must find is fine. Names discovered through runtime
inspection are the ones to write down; the internals you had to read to find them are not.

Keep it to what the code actually needs, and prefer one table over paths scattered through prose. Keep the
*explanation* on the engineering side of the line: say what the node does on screen and why the code treats it
that way, not what the game's source does inside it.

## Reporting Visual Evidence

Whenever you claim something was proved visually (a screenshot, a crop, a pixel comparison, a before/after
render), list the concrete image file path(s) that back the claim in the final summary. No visual claim without
its image path.

## Public and Private Material

This repository is public. Internal R&D lives in the private companion `tfoxy/sts2-couch-coop-internal`, checked out
at `private/` (gitignored; `scripts/install-agent-config.sh` links every worktree's `private` to the main checkout's).
Maintainers with access: `git clone git@github.com:tfoxy/sts2-couch-coop-internal.git private`.

- **Public:** code, tests, fixtures, wire and file-format specs, user, integration and contributor docs, and
  benchmarks with instructions to run them.
- **Private:** research reports and results, experiment write-ups, performance investigations and ledgers,
  handoffs, plans and roadmaps, design explorations, agent definitions and skills that encode project expertise,
  device and rig specifics.
- Source comments state the contract and the reason, not the measurement log: no device numbers, round or gate
  tags, or citations of private documents.
- Public commits, PR bodies, release notes and CI logs never quote or cite `private/` content.
- `scripts/check-public-tree.py` enforces a markdown allowlist and a denylist (`scripts/validate.sh`, the pre-push
  hook and the release workflow). A new public `.md` file must be added to `scripts/public-tree.conf`.

@private/AGENTS.md
