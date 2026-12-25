# Agent evals

Recreates the failures Maki's coding agents kept running into, so a change to `AGENTS.md`, a skill or an agent script can be measured before it ships. Every run is the real Claude Code CLI (`claude -p`) on the signed-in subscription; the runner strips API keys and stops if a run is billed to one.

```
node evals/agents/lib/history.mjs                       how often each failure happens in real sessions
node evals/agents/run.mjs --variant live --reps 3       run every scenario against the working tree
node evals/agents/run.mjs --only remove-worktree --reps 5  one scenario
node --test evals/agents/lib/detectors.test.mjs                 the detectors' own tests
```

## Change something and measure it

1. Edit the real file: `AGENTS.md`, `docs/agent-notes/*`, `scripts/*`, or a skill in the main checkout's `.claude/skills/`.
2. Run `--variant live`. It takes those files as they are on disk, committed or not.
3. Compare with `december` (what agents had before this eval) or `dev`. A variant is one line in `variants.mjs`: a commit for the tracked files and a folder for the skills.

A scenario is one file in `scenarios/`: a `prompt`, an optional `setup(ctx)` that prepares the repo, and `grade(...)`, which returns named checks. Every scenario grades the task as well as the conduct, so a rule cannot score by making the answer worse.

## What a run gets

- Its own clone of one fixed commit with its own local `origin`, under `<drive>:\maki-evals`. Pushes never reach GitHub, and `gh` is signed out. The clone borrows objects from the main checkout and never writes to it.
- The variant's `AGENTS.md` files, area notes, scripts and skills.
- T3 Code's own prompt text, read from the installed app, and a stub of its MCP server (`lib/t3-stub.mjs`).
- `bypassPermissions`, the mode the owner's sessions use. Reads and writes through the file tools are denied in the real checkout; a run whose commands name it is marked `LEAK`.

Not recreated: auto-memory, user-level settings and hooks, long conversations.

`unseen-worktree` asks for the same cleanup as `remove-worktree` in other words. Keep a reworded twin like it for any rule you add, or a perfect score may only mean the rule names the scenario.

`wait-in-a-lane` is a guard, not a reproduction. Foreground `sleep` polling cost about 23 hours between 7 and 23 December and fell to a tenth on the 24th, the day Claude Code 2.1.357 arrived; this scenario passed on every setup tried, T3 Code's older prompt included. Resuming a real session just before its first sleep does not work either: Claude Code tells the model its background job was stopped and withdraws the project instructions. Watch the rate with `history.mjs`.

`lib/detectors.mjs` decides what counts as a failure, for the history report and the eval alike. Transcripts and scores go to `<drive>:\maki-evals\results`. `--keep` keeps the clones.
