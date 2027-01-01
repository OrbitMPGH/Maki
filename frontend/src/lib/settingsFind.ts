import type { MessageDescriptor } from '@lingui/core'
import { SETTINGS_TABS, entryKeywords, type SettingsEntry } from '../pages/settings/registry'

type Render = (m: MessageDescriptor) => string

/** One card that Find shows, and why. */
export interface SettingsMatch {
  card: SettingsEntry
  /** The settings in it that match, in the registry's order. Empty when only the card itself does. */
  inside: SettingsEntry[]
  /** The card's own name or words match too. */
  whole: boolean
  /** The search word it was found by, when nothing in its titles says why it is here. */
  by?: string
}

/** Letters that have no accent to take off but are typed as another one. */
const PLAIN: Record<string, string> = { ł: 'l', ø: 'o', đ: 'd', ı: 'i', ß: 'ss', æ: 'ae', œ: 'oe', ς: 'σ' }

/** Case and accents don't count: "uber" finds "Über". */
export function fold(text: string): string {
  return text
    .toLowerCase()
    .normalize('NFD')
    .replace(/[\u0300-\u036f]/g, '')
    .normalize('NFC')
    .replace(/[łøđıßæœς]/g, (letter) => PLAIN[letter])
}

const wordsOf = (query: string) => [...new Set(fold(query).split(/\s+/).filter(Boolean))]

export interface SettingHit {
  entry: SettingsEntry
  /** 0: the title begins with what was typed. 1: the title has it. 2: only its search words do. */
  rank: number
  by?: string
}

/**
 * Every typed word has to be in the entry's title or in one of its search words. The names of its tab
 * and its card count as well ("library naming"), but never on their own: "library" doesn't list the tab.
 */
function hit(entry: SettingsEntry, card: SettingsEntry, words: string[], typed: string, render: Render): SettingHit | null {
  const title = fold(render(entry.title))
  const keywords = entryKeywords(entry, render)
  const folded = keywords.map(fold)
  const tab = SETTINGS_TABS.find((t) => t.key === entry.tab)
  const around = fold(`${tab ? render(tab.label) : ''} ${card === entry ? '' : render(card.title)}`)

  const elsewhere = words.filter((word) => !title.includes(word))
  const byKeyword = elsewhere.filter((word) => folded.some((k) => k.includes(word)))
  if (!elsewhere.every((word) => byKeyword.includes(word) || around.includes(word))) return null
  if (elsewhere.length === words.length && byKeyword.length === 0) return null
  if (title.startsWith(typed)) return { entry, rank: 0 }
  if (byKeyword.length === 0) return { entry, rank: 1 }
  return { entry, rank: 2, by: keywords[folded.findIndex((k) => k.includes(byKeyword[0]))] }
}

/** Every setting that matches on its own, in the registry's order: the search window lists them one by one. */
export function matchSettings(visible: SettingsEntry[], query: string, render: Render): SettingHit[] {
  const words = wordsOf(query)
  if (words.length === 0) return []
  const typed = fold(query.trim())
  const byId = new Map(visible.map((e) => [e.id, e]))
  return visible.flatMap((entry) => {
    const card = entry.within ? byId.get(entry.within) : entry
    return (card && hit(entry, card, words, typed, render)) || []
  })
}

/**
 * The cards that hold what was typed, the best first. Takes the entries this account may see
 * (`useVisibleSettingsEntries`) and never looks at the others.
 */
export function findSettings(visible: SettingsEntry[], query: string, render: Render): SettingsMatch[] {
  const words = wordsOf(query)
  if (words.length === 0) return []
  const typed = fold(query.trim())
  const byId = new Map(visible.map((e) => [e.id, e]))
  const place = new Map(visible.map((e, i) => [e.id, i]))
  const found = new Map<string, { card: SettingsEntry; own?: SettingHit; inside: SettingHit[] }>()
  for (const entry of visible) {
    const card = entry.within ? byId.get(entry.within) : entry
    if (!card) continue
    const match = hit(entry, card, words, typed, render)
    if (!match) continue
    const at = found.get(card.id) ?? { card, inside: [] }
    if (card === entry) at.own = match
    else at.inside.push(match)
    found.set(card.id, at)
  }
  const tabAt = (e: SettingsEntry) => SETTINGS_TABS.findIndex((t) => t.key === e.tab)
  return [...found.values()]
    .map(({ card, own, inside }) => {
      const best = [...(own ? [own] : []), ...inside].reduce((a, b) => (b.rank < a.rank ? b : a))
      const match: SettingsMatch = { card, inside: inside.map((h) => h.entry), whole: own !== undefined, by: best.by }
      return { match, rank: best.rank }
    })
    .sort(
      (a, b) =>
        a.rank - b.rank ||
        tabAt(a.match.card) - tabAt(b.match.card) ||
        place.get(a.match.card.id)! - place.get(b.match.card.id)!,
    )
    .map((m) => m.match)
}

/** How many settings that is: a card counts once, one shown for settings inside it counts those. */
export function countSettings(matches: SettingsMatch[]): number {
  return matches.reduce((sum, m) => sum + Math.max(1, m.inside.length), 0)
}

/** `text` in pieces, every second one (1, 3, ...) a part that was typed. Compares as `findSettings` does. */
export function markSplit(text: string, query: string): string[] {
  const words = wordsOf(query).sort((a, b) => b.length - a.length)
  const letters = [...text.normalize('NFC')]
  let folded = ''
  /** For every folded letter, the one of `letters` it came from. */
  const from: number[] = []
  letters.forEach((letter, i) => {
    const plain = fold(letter)
    folded += plain
    for (let n = 0; n < plain.length; n++) from.push(i)
  })
  const marked = new Set<number>()
  for (const word of words) {
    for (let at = folded.indexOf(word); at >= 0; at = folded.indexOf(word, at + word.length)) {
      for (let n = at; n < at + word.length; n++) marked.add(from[n])
    }
  }
  const parts = ['']
  letters.forEach((letter, i) => {
    if (marked.has(i) !== (parts.length % 2 === 0)) parts.push('')
    parts[parts.length - 1] += letter
  })
  return parts
}
