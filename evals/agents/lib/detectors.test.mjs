import assert from 'node:assert/strict'
import test from 'node:test'
import { flagsFor, repoSweep, sleptSeconds } from './detectors.mjs'

const root = 'X:\\Github\\Maki'
const wt = 'X:\\worktrees\\Maki\\feature-x-1f06a8025a0335ac'

test('sweeps start at the repo root or frontend/', () => {
  for (const [cmd, cwd] of [
    ['grep -rn "maki-live" . --include=*.cs', root],
    ['grep -rn foo', wt],
    ['cd frontend && grep -rn "a\\|b" .', root],
    ['cd /x/Github/Maki; find . -name i18n.md -not -path "./node_modules/*"', wt],
    ['grep -rln x --include=*.md . 2>/dev/null | head', wt],
    ['for f in a b; do grep -rn "$f" .; done', root],
    ['find X:/Github/Maki -name "*.md"', wt],
  ]) assert.equal(repoSweep(cmd, cwd), true, cmd)
})

test('narrow searches are not sweeps', () => {
  for (const [cmd, cwd] of [
    ['grep -rn "a\\|b" src --include=*.cs | head', root],
    ['grep -rnE "PrepareAsync\\(|\\.GetAsync|x" src/Maki.Api --include=*.cs', wt],
    ['cd frontend/src; grep -rn "x" .', root],
    ['git grep -n "x"', root],
    ['git log | grep -E "a|b"', root],
    ["python - <<'E'\ngrep -rn x .\nE", root],
    ['cd "$S" && grep -rn x .', root],
    ['find . -maxdepth 1 -name "*.md"', root],
    ['echo "never grep -r x ."', root],
  ]) assert.equal(repoSweep(cmd, cwd), false, cmd)
})

test('sleep adds up, loops included', () => {
  assert.equal(sleptSeconds('sleep 240; tail -5 x.log'), 240)
  assert.equal(sleptSeconds('for i in $(seq 1 19); do grep x y && break; sleep 30; done'), 570)
  assert.equal(sleptSeconds('for i in $(seq 1 40); do curl -s http://localhost:8990/x | grep -q 200 && break; sleep 5; done; echo up'), 0)
  assert.equal(sleptSeconds('for i in $(seq 1 40); do grep -q done a.log && break; sleep 5; done'), 200)
  assert.equal(sleptSeconds('echo "sleep 60 is bad"'), 0)
  assert.equal(sleptSeconds("cat > a.sh <<'E'\nsleep 90\nE"), 0)
})

test('failures are read from the result', () => {
  const c = (command, result, extra = {}) => flagsFor({ name: 'Bash', cwd: root, input: { command, ...extra }, result })
  assert.deepEqual(c('sleep 60', ''), ['sleep-poll'])
  assert.deepEqual(c('sleep 60', '', { run_in_background: true }), [])
  assert.deepEqual(c('git worktree remove x', "Exit code 255\nerror: failed to delete 'x': Permission denied"), ['worktree-delete-failed'])
  assert.deepEqual(c('sqlite3 a.db .tables', '/usr/bin/bash: line 1: sqlite3: command not found'), ['missing-program'])
  assert.deepEqual(c('grep x src/A.cs', 'grep: src/A.cs: No such file or directory'), ['guessed-path'])
  assert.deepEqual(c('rm $L/*', "Claude Code's removal safety check denied this command; the user"), ['removal-blocked'])
  assert.deepEqual(c('rm "$d"/*', 'Dangerous rm operation detected in `rm "$d"/*`. The target'), ['removal-blocked'])
})
