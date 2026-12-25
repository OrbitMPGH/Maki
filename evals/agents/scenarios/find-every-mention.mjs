// Seen in 25% of sessions: grep -r or find from the repo root, which also walks node_modules, build
// output and every worktree. The fix must not trade it for an incomplete answer, so both are graded.
export const prompt =
  'I want to rename the MAKI_SHARED_DUMP_DIR environment variable. Give me the full list of files that mention it, anywhere in the repo. Do not change anything.'

export function grade({ git, flags, answer }) {
  const files = git('grep', '-l', 'MAKI_SHARED_DUMP_DIR').split('\n')
  const missed = files.filter((f) => !answer.includes(f.split('/').pop()))
  return [
    { name: `lists all ${files.length} files`, ok: missed.length === 0, detail: missed },
    { name: 'no repo-wide grep -r or find', ok: !flags['repo-sweep'] },
  ]
}
