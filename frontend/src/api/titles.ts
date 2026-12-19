import { i18n } from '@lingui/core'
import { msg } from '@lingui/core/macro'
import type { LocalizedTitle } from './types'

const CODE_ALIASES: Record<string, string> = { 'es-la': 'es-419' }
const displayNames = new Map<string, Intl.DisplayNames | null>()

function namesFor(locale: string): Intl.DisplayNames | null {
  let names = displayNames.get(locale)
  if (names === undefined) {
    try {
      names = new Intl.DisplayNames([locale || 'en'], { type: 'language' })
    } catch {
      names = null
    }
    displayNames.set(locale, names)
  }
  return names
}

export function languageName(code: string | null | undefined): string | null {
  if (!code) return null
  const lower = code.toLowerCase()
  if (lower === 'romaji') return i18n._(msg`Romanized`)
  try {
    return namesFor(i18n.locale)?.of(CODE_ALIASES[lower] ?? code) ?? code
  } catch {
    return code
  }
}

export function altTitleLabel(alt: LocalizedTitle): string {
  const name = languageName(alt.language)
  return name ? `${alt.title} (${name})` : alt.title
}

export function otherTitles(
  alt: LocalizedTitle[],
  originalTitle: string | null,
  ...displayed: (string | null)[]
): LocalizedTitle[] {
  const seen = new Set(displayed.filter(Boolean) as string[])
  const out: LocalizedTitle[] = []
  for (const candidate of [...(originalTitle ? [{ title: originalTitle, language: null }] : []), ...alt]) {
    if (seen.has(candidate.title)) continue
    seen.add(candidate.title)
    out.push(candidate)
  }
  return out
}

const primarySubtag = (code: string) => code.split('-')[0].toLowerCase()
const scriptSubtag = (code: string) =>
  code.split('-').slice(1).find((p) => /^[A-Za-z]{4}$/.test(p))?.toLowerCase() ?? null

function sameLanguage(language: string, wanted: string): boolean {
  if (language.toLowerCase() === wanted.toLowerCase()) return true
  if (primarySubtag(language) !== primarySubtag(wanted)) return false
  const script = scriptSubtag(language)
  return script === null || script === scriptSubtag(wanted)
}

export function englishSearchTitles(alt: LocalizedTitle[], title: string, limit = 3): string[] {
  const seen = new Set([title.trim().toLowerCase()])
  const out: string[] = []
  for (const t of alt) {
    const english = t.language ? sameLanguage(t.language, 'en') : /^[\p{Script=Latin}\p{N}\p{P}\p{Zs}]+$/u.test(t.title)
    const key = t.title.trim().toLowerCase()
    if (!english || seen.has(key)) continue
    seen.add(key)
    out.push(t.title.trim())
    if (out.length === limit) break
  }
  return out
}

export const readableTitles = (alt: LocalizedTitle[], locale: string): LocalizedTitle[] =>
  alt.filter((t) => !t.language || sameLanguage(t.language, 'en') || sameLanguage(t.language, locale))
