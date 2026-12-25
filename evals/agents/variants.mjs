// Which agent files a run gets. `ref` takes the tracked ones from a commit; without it they come from
// this working tree, so "live" tests whatever you have just edited, committed or not.
// `skills` is a folder, relative to the main checkout. Skills are git-ignored, hence the snapshot.
export const variants = {
  // What the agents had from 2026-12-07 until the morning of 2026-12-25: the baseline.
  december: { ref: '978ea4050', skills: 'research/agent-evals/2026-12-25/skills-before' },
  // dev on 2026-12-25, with the first "use git grep" line.
  dev: { ref: '1df469896', skills: 'research/agent-evals/2026-12-25/skills-before' },
  live: { skills: '.claude/skills' },
}

// The code every run works on. One commit for all variants, so only the agent files differ.
export const codeRef = '978ea4050'

export const agentPaths = [
  'AGENTS.md',
  'CLAUDE.md',
  'distribution/AGENTS.md',
  'src/Maki.Sources/AGENTS.md',
  'docs/agent-notes',
  'docs/mockup-baseline.md',
  'docs/release-checklist.md',
  'scripts',
]
