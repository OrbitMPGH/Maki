import { cleanSynopsis } from '../synopsis'
import { GLOSSARY, type GlossaryEntry } from './terms'

export interface GlossaryMatch {
  start: number
  end: number
  entry: GlossaryEntry
}

export interface GlossaryOptions {
  allowExplicit: boolean
}

const TOKEN = /[\p{L}\p{N}'’]+/gu
const URL_TOKEN = /\S+:\/\/\S+/gu
const MAX_WORDS = 3

const tokenKey = (text: string) => (text.toLowerCase().replace(/’/g, "'").match(TOKEN) ?? []).join(' ')

const PHRASES = new Map<string, GlossaryEntry>()
const SUFFIXES = new Map<string, GlossaryEntry>()
for (const entry of GLOSSARY) {
  for (const alias of entry.aliases) {
    if (alias.startsWith('-')) SUFFIXES.set(alias.slice(1), entry)
    else PHRASES.set(tokenKey(alias), entry)
  }
}

const BY_TERM = new Map(GLOSSARY.map((entry) => [entry.term, entry]))

export function glossaryEntry(term: string): GlossaryEntry | undefined {
  return BY_TERM.get(term)
}

interface Token {
  word: string
  start: number
  end: number
}

/**
 * Every glossary word in `text`, longest phrase first, so "mahou shoujo" wins over "shoujo". A
 * name suffix (`Tanaka-kun`) only counts when the hyphen joins it straight onto the word before.
 */
function scan(text: string): GlossaryMatch[] {
  const tokens: Token[] = []
  for (const m of text.matchAll(TOKEN)) {
    let word = m[0].toLowerCase().replace(/’/g, "'")
    let end = m.index + m[0].length
    // "his senpai's sword": the possessive is not part of the word.
    if (word.length > 2 && word.endsWith("'s")) {
      word = word.slice(0, -2)
      end -= 2
    }
    tokens.push({ word, start: m.index, end })
  }
  // A phrase only spans spaces and hyphens, never "mahou. Shoujo" across a sentence.
  const joined = (a: Token, b: Token) => /^[ \u00a0\t-]+$/.test(text.slice(a.end, b.start))

  const found: GlossaryMatch[] = []
  let i = 0
  while (i < tokens.length) {
    let matched = false
    for (let n = Math.min(MAX_WORDS, tokens.length - i); n >= 1; n--) {
      if (n > 1 && tokens.slice(i, i + n - 1).some((t, k) => !joined(t, tokens[i + k + 1]))) continue
      const key = tokens.slice(i, i + n).map((t) => t.word).join(' ')
      const entry = PHRASES.get(key)
      if (entry) {
        found.push({ start: tokens[i].start, end: tokens[i + n - 1].end, entry })
        i += n
        matched = true
        break
      }
    }
    if (matched) continue

    const token = tokens[i]
    const suffix = SUFFIXES.get(token.word)
    const prev = tokens[i - 1]
    if (suffix && prev && prev.end === token.start - 1 && text[token.start - 1] === '-') {
      found.push({ start: token.start - 1, end: token.end, entry: suffix })
    }
    i++
  }
  return found
}

const allowed = (entry: GlossaryEntry, options: GlossaryOptions) => options.allowExplicit || !entry.explicit

/**
 * The glossary words inside one tag or genre name. Case does not matter in a tag, and a word that
 * is only explained on tags (`Go`) must be the whole name, so "Go-Kart Racing" is left alone.
 */
export function matchTag(name: string, options: GlossaryOptions): GlossaryMatch[] {
  const whole = tokenKey(name)
  return scan(name).filter(
    (m) => allowed(m.entry, options) && (!m.entry.tagsOnly || m.entry.aliases.some((a) => tokenKey(a) === whole)),
  )
}

export interface SynopsisContext {
  /** The series' tag names, for terms that are only explained in a matching kind of story. */
  tags: readonly string[]
  /** Text that was bold in the source: almost always a romanized title, so never explained. */
  titles?: readonly BoldTitle[]
}

/** A bold stretch of the source, and which occurrence of that text in the cleaned synopsis it is. */
export interface BoldTitle {
  text: string
  nth: number
}

const isAcronym = (entry: GlossaryEntry) => entry.term.length <= 3 && entry.term === entry.term.toUpperCase()

const WORD_CHAR = /[\p{L}\p{N}]/u

/** Where `needle` stands as whole words in `text`, so a bold "in" never stands for part of "ronin". */
function wholeWordsAt(text: string, needle: string): number[] {
  const found: number[] = []
  for (let at = text.indexOf(needle); at !== -1; at = text.indexOf(needle, at + needle.length)) {
    const before = at > 0 ? text[at - 1] : ''
    const after = text[at + needle.length] ?? ''
    if (!WORD_CHAR.test(before) && !WORD_CHAR.test(after)) found.push(at)
  }
  return found
}

function rangesOf(text: string, titles: readonly BoldTitle[]): [number, number][] {
  const ranges: [number, number][] = []
  for (const { text: needle, nth } of titles) {
    if (!needle.trim()) continue
    const at = wholeWordsAt(text, needle)[nth]
    if (at !== undefined) ranges.push([at, at + needle.length])
  }
  for (const m of text.matchAll(URL_TOKEN)) ranges.push([m.index, m.index + m[0].length])
  return ranges
}

/**
 * The glossary words worth explaining in a synopsis, each term once at its first use.
 *
 * Synopses are full of romanized titles ("Ojou-sama Hajimemasita") and character names ("Shota
 * Aikawa", "Amane Miko"), and both are capitalised. So a word only counts in lowercase: "a ronin",
 * "his hoobae". Acronyms count in capitals, proper nouns either way, and era names only before
 * "period", "era" or "dynasty", which keeps "Ritsu Sengoku" a person.
 */
export function matchSynopsis(text: string, context: SynopsisContext, options: GlossaryOptions): GlossaryMatch[] {
  const skip = rangesOf(text, context.titles ?? [])
  const tags = new Set(context.tags)
  const seen = new Set<string>()
  const out: GlossaryMatch[] = []

  for (const m of scan(text)) {
    const { entry } = m
    if (seen.has(entry.term) || entry.tagsOnly || !allowed(entry, options)) continue
    if (entry.context && !entry.context.some((tag) => tags.has(tag))) continue

    const raw = text.slice(m.start, m.end)
    if (!entry.proper) {
      // Capitals only for the acronym itself; "boys love" spelled out is ordinary lowercase.
      const expected = isAcronym(entry) && raw.length <= 3 ? raw.toUpperCase() : raw.toLowerCase()
      if (raw !== expected) continue
    }
    if (entry.follow) {
      const next = /^[\s-]+([\p{L}]+)/u.exec(text.slice(m.end, m.end + 24))
      if (!next || !entry.follow.includes(next[1].toLowerCase())) continue
    }
    if (skip.some(([a, b]) => m.start < b && m.end > a)) continue

    seen.add(entry.term)
    out.push(m)
  }
  return out
}

const BOLD = /\*\*([\s\S]+?)\*\*|__([^_\n]+)__/g

/**
 * The stretches that were bold in a raw Markdown synopsis, each pinned to its own occurrence, so a
 * bold "senpai" skips that one and the plain "senpai" later in the text is still explained.
 */
export function boldTitles(raw: string | null | undefined): BoldTitle[] {
  if (!raw) return []
  return [...raw.matchAll(BOLD)].map((m) => {
    const text = cleanSynopsis(m[1] ?? m[2]) ?? ''
    const before = cleanSynopsis(raw.slice(0, m.index).replace(/\*\*|__/g, '')) ?? ''
    return { text, nth: text ? wholeWordsAt(before, text).length : 0 }
  })
}
