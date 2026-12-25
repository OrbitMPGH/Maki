import assert from 'node:assert/strict'
import { execFileSync, spawn, spawnSync } from 'node:child_process'
import fs from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import test from 'node:test'
import { fileURLToPath } from 'node:url'

const script = fileURLToPath(new URL('./remove-worktree.mjs', import.meta.url))
const git = (cwd, ...a) => execFileSync('git', a, { cwd, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }).trim()

function setup(t) {
  const dir = fs.realpathSync.native(fs.mkdtempSync(path.join(os.tmpdir(), 'maki-rmwt-')))
  t.after(() => fs.rmSync(dir, { recursive: true, force: true, maxRetries: 5, retryDelay: 200 }))
  const main = path.join(dir, 'main')
  git(dir, 'init', '-q', '--bare', '-b', 'dev', 'origin.git')
  git(dir, 'init', '-q', '-b', 'dev', 'main')
  for (const [k, v] of [['user.name', 'T'], ['user.email', 't@example.invalid']]) git(main, 'config', k, v)
  fs.writeFileSync(path.join(main, '.gitignore'), 'node_modules\n')
  git(main, 'add', '-A')
  git(main, 'commit', '-qm', 'one')
  git(main, 'remote', 'add', 'origin', path.join(dir, 'origin.git'))
  git(main, 'push', '-q', 'origin', 'dev')
  const tree = path.join(dir, 'wt', 'feature-x')
  git(main, 'worktree', 'add', '-q', '-b', 'feature/x', tree)
  git(main, 'push', '-q', 'origin', 'feature/x')
  return { dir, main, tree }
}
const remove = (cwd, ...args) => spawnSync(process.execPath, [script, ...args], { cwd, encoding: 'utf8' })

test('removes a merged worktree while a process runs in it, and leaves a junction target alone', async (t) => {
  const { dir, main, tree } = setup(t)
  const target = path.join(dir, 'shared')
  fs.mkdirSync(target)
  fs.writeFileSync(path.join(target, 'keep.txt'), 'keep')
  const deep = path.join(tree, 'node_modules', ...Array(8).fill('a-rather-long-package-folder-name'))
  fs.mkdirSync(deep, { recursive: true })
  fs.symlinkSync(target, path.join(tree, 'node_modules', 'linked'), 'junction')
  const session = spawn(process.execPath, ['-e', 'setTimeout(() => {}, 60000)'], { cwd: tree })
  await new Promise((r) => setTimeout(r, 300))
  const r = remove(tree, 'feature/x')
  session.kill()
  assert.equal(r.status, 0, r.stderr)
  assert.ok(!git(main, 'worktree', 'list').includes('feature-x'))
  assert.equal(git(main, 'branch', '--list', 'feature/x'), '')
  assert.equal(git(main, 'ls-remote', '--heads', 'origin', 'feature/x'), '')
  assert.deepEqual(fs.existsSync(tree) ? fs.readdirSync(tree) : [], [])
  assert.ok(fs.existsSync(path.join(target, 'keep.txt')))
})

test('keeps uncommitted files, unmerged commits and the main checkout', (t) => {
  const { main, tree } = setup(t)
  fs.writeFileSync(path.join(tree, 'wip.txt'), 'x')
  assert.match(remove(main, tree).stderr, /uncommitted files/)
  git(tree, 'add', '-A')
  git(tree, 'commit', '-qm', 'two')
  assert.match(remove(main, 'feature-x').stderr, /commits that are not on/)
  assert.match(remove(main, main).stderr, /main checkout/)
  assert.match(remove(main, 'nope').stderr, /No worktree matches/)
  assert.ok(fs.existsSync(path.join(tree, 'wip.txt')))
})

test('says so when origin cannot be reached, and does not call the branch gone', (t) => {
  const { dir, main } = setup(t)
  git(main, 'remote', 'set-url', 'origin', path.join(dir, 'nowhere.git'))
  const r = remove(main, 'feature/x')
  assert.equal(r.status, 1)
  assert.match(r.stderr, /origin could not be asked/)
  assert.doesNotMatch(r.stdout, /already gone/)
})

test('finishes what an earlier run left half deleted', (t) => {
  const { main, tree } = setup(t)
  fs.rmSync(path.join(tree, '.gitignore'))
  const r = remove(main, 'feature/x')
  assert.equal(r.status, 0, r.stderr)
  assert.equal(git(main, 'branch', '--list', 'feature/x'), '')
})

test('keeps a branch with unmerged commits only on origin, and never deletes dev or main', (t) => {
  const { main, tree } = setup(t)
  git(tree, 'commit', '-q', '--allow-empty', '-m', 'two')
  git(tree, 'push', '-q', 'origin', 'feature/x')
  git(tree, 'reset', '-q', '--hard', 'HEAD~1')
  assert.match(remove(main, 'feature/x').stderr, /origin\/feature\/x has commits that are not on/)
  assert.ok(fs.existsSync(path.join(tree, '.git')))
  git(main, 'checkout', '-q', '--detach')
  git(tree, 'checkout', '-q', 'dev')
  assert.match(remove(main, 'dev').stderr, /never deletes/)
  assert.equal(git(main, 'branch', '--list', '--format=%(refname:short)', 'dev'), 'dev')
})
