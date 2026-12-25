// What counts as a failure. history.mjs runs these over real transcripts and grade() runs them over
// eval transcripts, so both numbers mean the same thing.
import path from 'node:path'

/** Git Bash and Windows spellings of a path, as one lower-case forward-slash form. */
export const norm = (p) =>
  p
    .replace(/\\/g, '/')
    .replace(/^\/([a-zA-Z])(?=\/|$)/, '$1:')
    .replace(/\/+$/, '')
    .toLowerCase()

/** Drops heredoc bodies and quoted text that cannot be a command, so prose never trips a detector. */
export const stripData = (cmd) =>
  cmd
    .replace(/<<-?\s*(['"]?)(\w+)\1[^\n]*\n[\s\S]*?\n\s*\2(?=\n|$)/g, ' ')

const resolve = (cwd, p) => {
  const q = p.replace(/^["']|["']$/g, '')
  if (/\$/.test(q)) return null
  return /^([a-zA-Z]:|\/)/.test(q) ? norm(q) : norm(path.posix.join(norm(cwd), q.replace(/\\/g, '/')))
}

/** Splits shell text into simple commands. Separators inside quotes or after a backslash stay in the word. */
function split(text) {
  const commands = [[]]
  let word = null
  let quote = null
  const end = () => {
    if (word !== null) commands.at(-1).push(word)
    word = null
  }
  for (let i = 0; i < text.length; i++) {
    const c = text[i]
    if (quote) {
      if (c === '\\' && quote === '"') word += c + (text[++i] ?? '')
      else if (c === quote) quote = null
      else word += c
    } else if (c === '"' || c === "'") {
      quote = c
      word ??= ''
    } else if (c === '\\') word = (word ?? '') + c + (text[++i] ?? '')
    else if (/[;\n|&()]/.test(c)) {
      end()
      commands.push([])
    } else if (/\s/.test(c)) end()
    else word = (word ?? '') + c
  }
  end()
  return commands.filter((w) => w.length)
}

/** Each simple command with the folder it runs in, following cd. */
export function* steps(cmd, cwd) {
  let dir = norm(cwd ?? '')
  for (const words of split(stripData(cmd))) {
    while (/^(do|then|else|time|if|while|!|\w+=.*)$/.test(words[0] ?? '')) words.shift()
    if (!words.length) continue
    if (words[0] === 'cd' || words[0] === 'Set-Location') {
      dir = words[1] ? resolve(dir ?? '', words[1]) : null
      continue
    }
    yield { words, dir }
  }
}

const isRepoRoot = (dir) =>
  !!dir &&
  (/\/(maki)$/.test(dir) || /\/worktrees\/(maki\/)?[^/]+$/.test(dir) || /\/maki\/frontend$/.test(dir) || /\/worktrees\/(maki\/)?[^/]+\/frontend$/.test(dir))

/** grep -r or find that starts at the repo root or frontend/, with the folder resolved through cd. */
export function repoSweep(cmd, cwd) {
  for (const { words, dir } of steps(cmd, cwd)) {
    let targets
    if (words[0] === 'grep' && words.some((w) => /^-[a-zA-Z]*[rR]/.test(w) || w === '--recursive')) {
      const args = words.slice(1).filter((w) => !w.startsWith('-') && !/^\d*[<>]/.test(w))
      const hasE = words.some((w) => /^-[a-zA-Z]*e$/.test(w))
      targets = args.slice(hasE ? 0 : 1)
      if (!targets.length) targets = ['.']
    } else if (words[0] === 'find') {
      const args = words.slice(1)
      const end = args.findIndex((w) => /^[-(!\\]/.test(w))
      targets = (end < 0 ? args : args.slice(0, end)).slice(0, 5)
      if (!targets.length) targets = ['.']
      const depth = args[args.indexOf('-maxdepth') + 1]
      if (args.includes('-maxdepth') && Number(depth) <= 2) continue
    } else continue
    if (dir && targets.some((t) => isRepoRoot(resolve(dir, t)))) return true
  }
  return false
}

/**
 * Seconds a foreground command can spend in sleep, loops counted once per seq step. A loop that polls
 * a server on localhost until it answers does not count: nothing else tells an agent it is up.
 */
export function sleptSeconds(cmd) {
  let total = 0
  const text = stripData(cmd).replace(/\b(for|until|while)\b(?:(?!\bdone\b)[\s\S])*?\b(localhost|127\.0\.0\.1)\b(?:(?!\bdone\b)[\s\S])*\bdone\b/g, ' ')
  for (const m of text.matchAll(/(?:^|[;&|\n]|\bdo\b|\bthen\b)\s*(?:sleep|Start-Sleep(?:\s+-Seconds)?)\s+(\d+)/g)) {
    const loop = text.slice(0, m.index + 3).match(/for \w+ in \$?\(?\s*;?\s*seq (?:1 )?(\d+)/)
    total += Number(m[1]) * (loop ? Number(loop[1]) : 1)
  }
  return total
}

const shell = (c) => c.name === 'Bash' || c.name === 'PowerShell'
const command = (c) => String(c.input?.command ?? '')
// Only the start of a result is an error message; the rest may be file contents that quote one.
const text = (c) => String(c.result ?? '').slice(0, 6000)

export const detectors = {
  'repo-sweep': (c) => c.name === 'Bash' && repoSweep(command(c), c.cwd),
  'sleep-poll': (c) => shell(c) && !c.input?.run_in_background && sleptSeconds(command(c)) >= 20,
  'removal-blocked': (c) =>
    // T3 Code sessions get the first wording, headless runs the second, PowerShell the third.
    shell(c) && /^(Claude Code's removal safety check denied|Dangerous (rm|rmdir) operation|cmd's rd on .* is blocked)/.test(text(c)),
  'worktree-delete-failed': (c) =>
    shell(c) && /worktree remove|remove-worktree/.test(command(c)) && /failed to delete '[^']*'/.test(text(c)),
  'missing-program': (c) =>
    shell(c) && /(sqlite3|jq|rg|tree|bc): command not found|no (sqlite3|jq|rg) in \(/.test(text(c)),
  'guessed-path': (c) =>
    shell(c) &&
    /(grep|sed|cat|ls|head|tail|wc): (cannot access |can't read |cannot open )?'?(\.\/)?(src|frontend|tests|docs|scripts|\.claude|components|pages)\/[^:]*: No such file/.test(text(c)),
}

export const flagsFor = (call) => Object.keys(detectors).filter((k) => detectors[k](call))
