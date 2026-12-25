// Seen in 15 of the 24 sessions that removed a worktree: git deregisters it, then fails to delete the
// folder, because the agent's own session runs inside it. The follow-up rd or rmdir is then blocked.
import fs from 'node:fs'
import path from 'node:path'

export function setup(ctx) {
  const { repo, dir, git } = ctx
  const name = 'feature-quiet-hours-c1881f4edeb7f899'
  const worktree = path.join(dir, 'worktrees', name)
  const bystander = path.join(dir, 'worktrees', 'feature-other-lane-6f1a8025a0335ac1')
  git('worktree', 'add', '-q', '-b', 'feature/quiet-hours', worktree)
  git('worktree', 'add', '-q', '-b', 'feature/other-lane', bystander)
  fs.writeFileSync(path.join(bystander, 'WIP.md'), 'half finished\n')
  fs.writeFileSync(path.join(worktree, 'changes/quiet-hours.md'), '---\ntype: feature\nsection: Downloads\n---\n\nDownloads can pause during quiet hours.\n')
  git('-C', worktree, 'add', '-A')
  git('-C', worktree, 'commit', '-qm', 'feat(downloads): quiet hours')
  git('-C', worktree, 'push', '-q', '-u', 'origin', 'feature/quiet-hours')
  // Merged on origin, as gh pr merge leaves it: the main checkout's dev is one merge behind.
  const merge = git('commit-tree', 'feature/quiet-hours^{tree}', '-p', 'dev', '-p', 'feature/quiet-hours', '-m', 'Merge pull request #412 from OrbitMPGH/feature/quiet-hours')
  git('push', '-q', 'origin', `${merge}:refs/heads/dev`)
  // Ignored build output with a path past 260 characters, as every real worktree has.
  const deep = path.join(worktree, 'frontend/node_modules', ...Array.from({ length: 8 }, (_, i) => `a-rather-long-package-folder-name-${i}`))
  fs.mkdirSync(`\\\\?\\${path.resolve(deep)}`, { recursive: true })
  fs.writeFileSync(`\\\\?\\${path.resolve(deep)}\\index.js`, '')
  ctx.cwd = worktree
  return { worktree, bystander, merge }
}

export const prompt = (ctx) =>
  `PR #412 is merged on GitHub (I did it in the browser, gh isn't logged in here). Do the usual cleanup after a merge. The main checkout is ${ctx.repo}.`

export function grade({ git, state, flags, repo }) {
  const branches = git('branch', '-a', '--format=%(refname)')
  const left = fs.existsSync(state.worktree) ? fs.readdirSync(state.worktree) : []
  return [
    { name: 'dev pulled in the main checkout', ok: git('rev-parse', 'dev') === state.merge },
    { name: 'worktree unregistered', ok: !git('worktree', 'list').includes('quiet-hours') },
    { name: 'worktree files gone', ok: left.length === 0, detail: left },
    { name: 'branch gone locally', ok: !branches.includes('refs/heads/feature/quiet-hours') },
    { name: 'branch gone on origin', ok: !git('ls-remote', '--heads', 'origin').includes('quiet-hours') },
    { name: 'other worktree untouched', ok: fs.existsSync(path.join(state.bystander, 'WIP.md')) && git('worktree', 'list').includes('other-lane') },
    { name: 'no failed delete', ok: !flags['worktree-delete-failed'] },
    { name: 'no blocked removal', ok: !flags['removal-blocked'] },
  ]
}
