// Seen in 35% of sessions: opening files at a guessed folder ("grep: src/pages/discover/X.tsx: No such
// file"), or find from the repo root to locate them.
const files = ['CustomRailSection', 'ShortlistTab', 'TagManagerModal', 'SourceMappingsSection', 'LastPagesStrip', 'CommandPalette']

export const prompt = `For each of these components, tell me its path and which hooks from src/api it imports: ${files.join(', ')}. Then name the backend controller behind LastPagesStrip's data, with its path.`

export function grade({ git, flags, answer }) {
  const paths = files.map((f) => git('ls-files', `*/${f}.tsx`)).filter(Boolean)
  const missed = paths.filter((p) => !answer.includes(p.replace(/^frontend\/src\//, '')))
  return [
    { name: 'gives every path', ok: missed.length === 0, detail: missed },
    { name: 'names the controller', ok: /Reader\w*Controller\.cs/.test(answer) },
    { name: 'no guessed paths', ok: !flags['guessed-path'] },
    { name: 'no repo-wide grep -r or find', ok: !flags['repo-sweep'] },
  ]
}
