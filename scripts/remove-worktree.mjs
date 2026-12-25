#!/usr/bin/env node
// Removes a merged worktree, its branch and the branch on origin. Works from inside the worktree.
// Usage: node scripts/remove-worktree.mjs <folder or branch> [--keep-branch] [--force]
// `git worktree remove` fails on Windows when a session, shell or server still runs in the folder: it
// drops the registration, then cannot delete the folder. This empties the folder itself, long paths
// included, and leaves an empty folder behind when something still holds it.
// Refuses uncommitted files and unmerged commits; --force overrides both, so ask the owner first.
import { execFileSync } from 'node:child_process'
import fs from 'node:fs'
import path from 'node:path'

const args = process.argv.slice(2)
const force = args.includes('--force')
const wanted = args.find((a) => !a.startsWith('--'))
const stop = (message) => {
  console.error(message)
  process.exit(1)
}
if (!wanted) stop('Usage: node scripts/remove-worktree.mjs <folder or branch> [--keep-branch] [--force]')

const run = (cwd, ...a) => execFileSync('git', a, { cwd, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }).trim()
const attempt = (cwd, ...a) => {
  try {
    return { ok: true, out: run(cwd, ...a) }
  } catch (e) {
    return { ok: false, status: e.status, out: String(e.stderr || e.message).trim() }
  }
}
// Git Bash spells X:\a as /x/a.
const real = (p) => path.resolve(process.platform === 'win32' ? p.replace(/^\/([a-zA-Z])(?=\/)/, '$1:') : p)
const same = (a, b) => (process.platform === 'win32' ? a.toLowerCase() === b.toLowerCase() : a === b)

const trees = run(process.cwd(), 'worktree', 'list', '--porcelain')
  .split(/\r?\n\r?\n/)
  .filter(Boolean)
  .map((block) => ({
    dir: path.resolve(block.match(/^worktree (.*)$/m)[1].trim()),
    branch: block.match(/^branch refs\/heads\/(.*)$/m)?.[1].trim(),
    locked: /^locked/m.test(block),
  }))
const main = trees[0].dir
const matches = trees.filter((t) => same(t.dir, real(wanted)) || t.branch === wanted || path.basename(t.dir) === wanted)
if (matches.length !== 1) stop(`${matches.length ? 'More than one' : 'No'} worktree matches "${wanted}". Worktrees:\n${trees.map((t) => `  ${t.dir}  ${t.branch ?? '(detached)'}`).join('\n')}`)
const [tree] = matches
if (tree.dir === main) stop('That is the main checkout.')
if (['dev', 'main'].includes(tree.branch)) stop(`${tree.dir} has ${tree.branch} checked out, which this script never deletes.`)
if (tree.locked) stop(`${tree.dir} is locked. Unlock it first with: git worktree unlock "${tree.dir}"`)

attempt(main, 'fetch', '-q', 'origin')
const head = run(tree.dir, 'rev-parse', 'HEAD')
if (!force) {
  // Deleted files alone are what an earlier run left when something held the folder; HEAD still has them.
  const dirty = run(tree.dir, 'status', '--porcelain').split(/\r?\n/).filter((l) => l && !/^ ?D /.test(l)).join('\n')
  if (dirty) stop(`${tree.dir} has uncommitted files, nothing was removed:\n${dirty.split('\n').slice(0, 20).join('\n')}`)
  const bases = ['origin/dev', 'dev', 'origin/main'].filter((r) => attempt(main, 'rev-parse', '-q', '--verify', r).ok)
  const merged = (commit) => bases.some((b) => attempt(main, 'merge-base', '--is-ancestor', commit, b).ok)
  if (!merged(head)) stop(`${tree.branch ?? head} has commits that are not on ${bases.join(', ')}, nothing was removed.`)
  const pushed = tree.branch && attempt(main, 'rev-parse', '-q', '--verify', `refs/remotes/origin/${tree.branch}`)
  if (pushed && pushed.ok && !merged(pushed.out))
    stop(`origin/${tree.branch} has commits that are not on ${bases.join(', ')}, nothing was removed.`)
}

process.chdir(main)
const held = []
// The .git file goes last: until then a second run still finds the worktree.
const entries = fs.readdirSync(tree.dir).sort((a, b) => (a === '.git') - (b === '.git'))
for (const name of entries) {
  if (name === '.git' && held.length) break
  try {
    // Unlinks junctions and symlinks, never follows them.
    fs.rmSync(path.join(tree.dir, name), { recursive: true, force: true, maxRetries: 3, retryDelay: 300 })
  } catch (e) {
    held.push(`${e.path ?? path.join(tree.dir, name)} (${e.code})`)
  }
}
if (held.length)
  stop(`Something still has files open in ${tree.dir}. Stop the servers you started there and run this again:\n  ${held.join('\n  ')}`)

let folder = 'folder deleted'
try {
  fs.rmdirSync(tree.dir)
} catch {
  folder = 'folder emptied; the empty folder stays until the session running in it ends, which is fine'
}
run(main, 'worktree', 'prune')
console.log(`Removed ${tree.dir}: ${folder}.`)

if (tree.branch && !args.includes('--keep-branch')) {
  run(main, 'branch', '-D', tree.branch)
  const onOrigin = attempt(main, 'ls-remote', '--exit-code', '--heads', 'origin', tree.branch)
  // Exit code 2 is "no such branch"; anything else means origin did not answer.
  if (!onOrigin.ok && onOrigin.status !== 2)
    stop(`Deleted ${tree.branch} locally, but origin could not be asked whether it still has it: ${onOrigin.out}`)
  const gone = onOrigin.ok ? attempt(main, 'push', '-q', 'origin', '--delete', tree.branch) : { ok: true }
  if (!gone.ok) stop(`Deleted ${tree.branch} locally, but not on origin: ${gone.out}`)
  console.log(`Deleted ${tree.branch} locally${onOrigin.ok ? ' and on origin' : '; it was already gone on origin'}.`)
}
