// The text T3 Code appends to Claude Code's system prompt, read from the installed app so the eval
// always tests the current one and none of it is copied into this repo.
import fs from 'node:fs'
import path from 'node:path'

export function t3Prompt() {
  const file = path.join(process.env.LOCALAPPDATA ?? '', 'Programs/t3code/resources/server.asar')
  if (!fs.existsSync(file)) return null
  const bundle = fs.readFileSync(file)
  const from = bundle.indexOf('t3CodeOrchestrationSections=(')
  const to = bundle.indexOf(',t3CodeOrchestrationInstructions=(', from)
  const waitFrom = bundle.indexOf('### Waiting\n\nTo wait for background work')
  const waitTo = bundle.indexOf('Put everything else in your final reply.', waitFrom)
  if (from < 0 || to < 0 || waitFrom < 0 || waitTo < 0) throw new Error('T3 Code changed its bundle; update lib/t3.mjs')
  const source = bundle.subarray(from, to).toString('utf8')
  const sections = (0, eval)(`(${source.slice(source.indexOf('=') + 1)})`)(true, {})
  const waiting = bundle.subarray(waitFrom, waitTo).toString('utf8').replace(/\\`/g, '`')
  return ["In case you're asked: you are running in T3 Code through the Claude Code harness.", ...sections, `${waiting}Put everything else in your final reply.`].join('\n\n')
}
