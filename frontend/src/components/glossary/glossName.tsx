import { Fragment, type FocusEvent, type ReactNode } from 'react'
import { matchTag, type GlossaryMatch, type GlossaryOptions } from '../../lib/glossary/match'
import type { GlossaryEntry } from '../../lib/glossary/terms'

export function underline(text: string, matches: readonly GlossaryMatch[], wrap: (word: string, m: GlossaryMatch) => ReactNode) {
  if (matches.length === 0) return text
  const parts: ReactNode[] = []
  let at = 0
  for (const m of matches) {
    if (m.start > at) parts.push(text.slice(at, m.start))
    parts.push(<Fragment key={m.start}>{wrap(text.slice(m.start, m.end), m)}</Fragment>)
    at = m.end
  }
  if (at < text.length) parts.push(text.slice(at))
  return parts
}

export interface GlossedName {
  entries: GlossaryEntry[]
  label: ReactNode
}

export function glossName(name: string, options: GlossaryOptions | null, display: string = name): GlossedName {
  const matches = options ? matchTag(name, options) : []
  if (matches.length === 0) return { entries: [], label: display }
  const seen = new Set<string>()
  const entries = matches.map((m) => m.entry).filter((e) => !seen.has(e.term) && seen.add(e.term))
  const word = (w: string) => <span className="gloss-word">{w}</span>
  return { entries, label: display === name ? underline(name, matches, word) : word(display) }
}

export function keyboardFocus(e: FocusEvent<HTMLElement>): boolean {
  return e.target instanceof HTMLElement && e.target.matches(':focus-visible')
}
