# AGENTS.md

Maki is a .NET 10 API (`src/`) and a Vite/React/Mantine SPA (`frontend/`). See [README.md](README.md). Before a release or smoke test, follow [docs/release-checklist.md](docs/release-checklist.md).

## Area notes

- `docs/agent-notes/<area>.md` holds each area's past decisions, rejected approaches, measured reasons and hazards: archive, auth, design-system, downloads, enhance, health, i18n, import-lists, infra, komga, native, notes, opds, pwa, reader-progress, recommendations, series-matching, stats-notifications, storybook, tests, watermarks. Nothing loads them, and nobody reads one whole: before changing an area, or proposing an approach that may already have been tried and ruled out, grep its note for the identifiers or the idea in question. Where a note disagrees with the code, the code wins; fix the note in the same change.
- Before building a UI mockup, follow the minimum path at the top of `docs/mockup-baseline.md`.
- `distribution/AGENTS.md` (eval harnesses, artifact builders, recommender history) and `src/Maki.Sources/AGENTS.md` (source plugins) load when you work in those folders.

## Checks

- `npm run check:all` in `frontend/` runs the CI checks (Release build with warnings as errors, tests, lint, secure-context, design drift, `tsc -b`, boot budget, conventions, catalogues, Storybook) side by side, and one failure does not stop the rest; `--serial` runs them one at a time. Run it before opening a PR, with `--release` for a release PR. `--skip-storybook` and `--skip-dotnet` shorten it while iterating. Tests that need libjxl or 7-Zip skip locally without them; CI fails them.
- `npm run check:conventions` is the fast one, and CI also runs it on every push to `dev`: settings registry marks, `since: 'next'` on new settings, no em dashes or filler in what you add, `changes/` front matter, constants that must move together.
- Type-check with `npx tsc -b`. `npx tsc --noEmit` checks nothing here (project references). `tsc` is TypeScript 7; `import 'typescript'` is still 6, see `docs/agent-notes/storybook.md` before changing either. If `npx tsc --version` says 6, run `npm ci`.

## Writing

- All user-facing text goes through `t`/`<Trans>`/`msg` (frontend) or `this.Fail(localizer, key)`/`ILocalizer` (backend), never raw English. After changing strings run `npx lingui extract --clean` in `frontend/` and commit `locales/`. Never translate other languages unless asked.
- Plain, direct sentences. Secondary text (eyebrows, hints, `description` props on `ModalHeading`, `EmptyState`, `PageHeader`) only when it adds a consequence, a limit, or a term's only explanation, in one sentence.
- Add a `changes/` entry when someone on the last release would notice the change ([changes/README.md](changes/README.md)). A fix to unreleased work adds nothing; edit that feature's entry instead.
- Keep code comments to the ones a reader needs.

## Work size and the owner loop

- Small (a fix, tweak, copy or style change, a one-session feature in a few files): commit straight to `dev`.
- Medium or large (a new page or subsystem, a migration, backend plus frontend, multi-session work, work the owner may drop): its own `feature/<name>` branch and worktree from `dev`, PR into `dev`. Unsure which: ask.
- Worktree: in T3 Code use `t3_worktree_status`, then `t3_worktree_handoff` (`baseRef: "dev"`, `startFromOrigin: true`) as the last call of the turn. By hand: `git worktree add .claude/worktrees/<name> -b feature/<name> dev`, then a real `npm ci` in its `frontend/`. Never the Agent tool's `isolation: "worktree"` (it can base on `main`), never copied or junctioned `node_modules`. Every edit, build and commit happens inside the worktree path, not the main checkout.
- Build, report back, adjust, as many rounds as it takes. Every report on UI changes comes with screenshots or a running instance from the worktree (backend 8990, frontend 5173). Leave UI iteration uncommitted until the owner has looked.
- A worktree instance copies the config dir without the dump (`robocopy .simulated <worktree>\.simulated /E /XF mangabaka.db* mangabaka.catalogue`) and runs with `MAKI_SHARED_DUMP_DIR=<main checkout>\.simulated`, except on a branch that changes what the dump install writes.
- Open a PR only when the owner says so (or the original request said to). Then: `npm run check:all`, push, PR titled as a Conventional Commit, body from `.github/pull_request_template.md` via `gh pr create --body-file` (`--body` and `--fill` skip the template; drop its HTML comments) (under 300 words, only what the diff can't show, only the Touches that apply, say what was not checked).
- Right after opening it, without reporting back first: a fresh Opus reviewer (Agent tool, effort medium) plus, if `orchestrator_capabilities` lists them, GPT 6.2 Sol (`codex_2`, `gpt-6.2-sol`, reasoningEffort medium) and Gemini 4 Neon (antigravity, `gemini-4-neon`, thought_level medium) reviewers via `delegate_task`, all launched at once with the same brief (PR number, base branch, agent notes that apply, no opinion of yours). Fix every finding or say in the handover why not, push, watch CI (`watch_pull_request`), fix failures, and hand over when green with the link, a summary and what you did not check.
- Merge only when the owner says so ("merge" while CI runs means merge once green). Then move notes worth keeping to `research/<topic>/<date>-<name>/` in the main checkout, `gh pr merge <n> --merge`, pull `dev`, and run `node scripts/remove-worktree.mjs <folder or branch>`: it removes the worktree and the branch, locally and on origin. Ask before removing a dropped branch.
- Remove a worktree only with that script. `git worktree remove` fails on Windows while your own session sits in the folder, and the harness refuses `rd` and `rm -rf` on it.

## Gotchas

- Search with `git grep -n` (several terms at once: `git grep -nE 'a|b'`) or a ripgrep-based search tool, never `grep -r` or `find` from the repo root or `frontend/`: those walk `node_modules`, build output and every worktree, and can take minutes. `git grep` skips untracked files (add `--untracked`) and ignored folders such as `research/` and `.artifacts/`; search those by naming the narrowest folder.
- Not installed: `sqlite3`, `jq`, `rg`. Use Python's `sqlite3` and `json`.
- The harness refuses a whole command when it contains `rm` on a bare variable. Write `"${DIR:?}"/*.svg` or the literal path.
- State lives in `MAKI_CONFIG_DIR` (`/config` in Docker, `%APPDATA%\Maki` on Windows). In dev set it to `.devconfig`; the `backend` launch preset uses the real APPDATA, so use `backend-dev` for anything destructive.
- Migrations: `node scripts/add-migration.mjs <Name>`, never plain `dotnet ef migrations add` (each would add a 5,000-line copy of the schema). Run it without a name after editing the newest migration by hand. To undo one, delete its two files and put `MakiDbContextModelSnapshot.cs` back to its state before that migration; `dotnet ef migrations remove` empties the snapshot. They apply on startup.
- `/` is a redirect (`StartPageRedirect`), not a page. `/discover` and `/home` bounce to `/` when unavailable, so a `/` redirect to either loops.
- Settings secrets are plaintext in `AppConfig` on purpose. Treat the config dir, backups and any copy of `maki.db` as credentials.
