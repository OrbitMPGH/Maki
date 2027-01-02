import {
  fuzzyFilter,
  plainMatch,
  prepareQuery,
  prepareTitle,
  type PreparedQuery,
  type PreparedTitle,
} from '../../lib/fuzzySearch'

/** How well a name fits what was typed, best first. */
export const FIT = {
  /** It is the name. */
  exact: 0,
  /** The name, or every typed word in it, starts that way. */
  starts: 1,
  /** It is somewhere in the name. */
  contains: 2,
  /** Not in the name: a setting's search word, a series one typo away. */
  other: 3,
} as const
export type Fit = (typeof FIT)[keyof typeof FIT]

export const MOST_SERIES = 8
export const MOST_SETTINGS = 5
export const MOST_PAGES = 5

export function nameFit(query: PreparedQuery, name: PreparedTitle): Fit | null {
  if (!query.raw) return null
  if (name.raw === query.raw || (query.spaced && name.spaced === query.spaced)) return FIT.exact
  if (
    name.raw.startsWith(query.raw) ||
    (query.spaced && name.spaced.startsWith(query.spaced)) ||
    (query.words.length > 0 && query.words.every((word) => name.words.some((w) => w.startsWith(word))))
  ) {
    return FIT.starts
  }
  return plainMatch(query, name) ? FIT.contains : null
}

export interface RankedSeries {
  id: number
  displayTitle: string
  lastReadAt?: string | null
  archivedAt: string | null
}

const readAt = (series: RankedSeries) => (series.lastReadAt ? Date.parse(series.lastReadAt) : 0)

/**
 * The series one of whose titles fits: the best fit first, then those you read, the latest first, then by
 * name. Archived ones stand last among their equals. The same words always give the same order.
 */
export function rankSeries<S extends RankedSeries>(
  series: readonly S[],
  text: string,
  titlesOf: (series: S) => readonly PreparedTitle[],
): { item: S; fit: Fit }[] {
  const query = prepareQuery(text)
  const found: { item: S; fit: Fit }[] = []
  if (!query.raw) return found
  for (const item of series) {
    let best: Fit | null = null
    for (const title of titlesOf(item)) {
      const fit = nameFit(query, title)
      if (fit !== null && (best === null || fit < best)) best = fit
      if (best === FIT.exact) break
    }
    if (best !== null) found.push({ item, fit: best })
  }
  if (found.length === 0) {
    for (const item of fuzzyFilter(series, text, titlesOf)) found.push({ item, fit: FIT.other })
  }
  return found.sort(
    (a, b) =>
      a.fit - b.fit ||
      Number(a.item.archivedAt !== null) - Number(b.item.archivedAt !== null) ||
      readAt(b.item) - readAt(a.item) ||
      a.item.displayTitle.localeCompare(b.item.displayTitle) ||
      a.item.id - b.item.id,
  )
}

/** Whether the library answers by itself, so the catalogue isn't asked. */
export const hasGoodMatch = (found: readonly { fit: Fit }[]) => found.some(({ fit }) => fit <= FIT.starts)

/**
 * How well an action fits: one of its phrases as a whole, or the start of one or of its name. Only the
 * start: "for" is in "Pick something for me" and means nothing there.
 */
export function actionFit(text: string, title: string, phrases: readonly string[]): Fit | null {
  const query = prepareQuery(text)
  if (!query.raw) return null
  let best: Fit | null = null
  for (const phrase of [title, ...phrases]) {
    const fit = nameFit(query, prepareTitle(phrase))
    if (fit !== null && fit <= FIT.starts && (best === null || fit < best)) best = fit
  }
  return best
}

export type FoundKind = 'series' | 'page' | 'setting' | 'action'

/** The one list, from the top. */
const PLACES: readonly (readonly [FoundKind, Fit])[] = [
  ['page', FIT.exact],
  ['setting', FIT.exact],
  ['series', FIT.exact],
  ['action', FIT.exact],
  ['series', FIT.starts],
  ['page', FIT.starts],
  ['setting', FIT.starts],
  ['action', FIT.starts],
  ['series', FIT.contains],
  ['page', FIT.contains],
  ['setting', FIT.contains],
  ['setting', FIT.other],
  ['series', FIT.other],
]

/**
 * Puts what each kind found into one list. Every kind comes in its own order, already cut to its limit.
 * Series one typo away stay out where something has the word itself: "settings" isn't "sitting".
 */
export function mergeRanked<T>(found: Record<FoundKind, readonly { row: T; fit: Fit }[]>): T[] {
  const named = Object.values(found).some((kind) => kind.some(({ fit }) => fit <= FIT.contains))
  return PLACES.filter(([kind, fit]) => !(named && kind === 'series' && fit === FIT.other)).flatMap(([kind, fit]) => found[kind].filter((f) => f.fit === fit).map((f) => f.row))
}

/** `found` with the best fits first, each in the order it came in, and no more than `most`. */
export const best = <F extends { fit: Fit }>(found: readonly F[], most: number): F[] =>
  [...found].sort((a, b) => a.fit - b.fit).slice(0, most)
