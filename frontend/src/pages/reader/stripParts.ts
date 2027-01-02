import type { ReactNode } from 'react'
import type { ReaderEnhance } from './prefs'
import type { ServerEnhance } from './useServerEnhance'

type PageSize = readonly [number, number]

/** One chapter's pages in the continuous strip, which holds at most two chapters. */
export interface StripPart {
  chapterId: number
  label: string
  /** The pages drawn, from the chapter's page `first` on. */
  urls: string[]
  first: number
  /** Each chapter page's [width, height], null where unknown. */
  sizes: readonly (PageSize | null)[] | null
  /** The share of the first page drawn that is left out from its top. */
  firstCut: number
  /** The share of the last page drawn that is left out from its bottom. */
  lastCut: number
  enhance: ReaderEnhance
  server: ServerEnhance | null
  /** What stands below the last page: the heading of the chapter after it. */
  divider: ReactNode
}

/** Where a chapter's pages sit in the flat list. */
export interface FlatPart {
  chapterId: number
  start: number
  count: number
}

/** Every page of the strip in one list. A page is known by its chapter and its number; its URL names both. */
export interface FlatStrip {
  srcs: string[]
  owners: { chapterId: number; page: number }[]
  index: ReadonlyMap<string, number>
  parts: FlatPart[]
}

export function flattenStrip(parts: readonly Pick<StripPart, 'chapterId' | 'urls' | 'first'>[]): FlatStrip {
  const srcs: string[] = []
  const owners: FlatStrip['owners'] = []
  const index = new Map<string, number>()
  const flat: FlatPart[] = []
  for (const { chapterId, urls, first } of parts) {
    flat.push({ chapterId, start: srcs.length, count: urls.length })
    urls.forEach((src, at) => {
      index.set(src, srcs.length)
      srcs.push(src)
      owners.push({ chapterId, page: first + at })
    })
  }
  return { srcs, owners, index, parts: flat }
}

export function sameStrip(a: FlatStrip, b: FlatStrip): boolean {
  return (
    a.srcs.length === b.srcs.length &&
    a.parts.length === b.parts.length &&
    a.parts.every((part, at) => part.chapterId === b.parts[at].chapterId && part.start === b.parts[at].start) &&
    a.srcs.every((src, at) => src === b.srcs[at]) &&
    a.owners.every((owner, at) => owner.page === b.owners[at].page)
  )
}

/**
 * The page the reader counts as current. The topmost one in the middle of the screen decides which
 * chapter that is; once that chapter's end has come into view, it is the chapter's last page, which can
 * be too short ever to reach the middle. The strip's own bottom does the same for the last chapter in it.
 */
export function currentStripPage(
  parts: readonly FlatPart[],
  /** The topmost page in the middle band, or null while a divider fills it. */
  inBand: number | null,
  presentId: number,
  /** Whether a chapter's end is in view with nothing around it still to change size. */
  endSeen: (part: number) => boolean,
  atBottom: boolean,
): { index: number; end: boolean } | null {
  const endOf = (part: number) => ({ index: parts[part].start + parts[part].count - 1, end: true })
  const last = parts.length - 1
  if (last < 0) return null
  if (atBottom && parts[last].count > 0 && endSeen(last)) return endOf(last)
  const part =
    inBand === null
      ? parts.findIndex((candidate) => candidate.chapterId === presentId)
      : parts.findIndex(({ start, count }) => inBand >= start && inBand < start + count)
  if (part < 0 || parts[part].count === 0) return null
  if (endSeen(part)) return endOf(part)
  return inBand === null ? null : { index: inBand, end: false }
}

/** What stands at a chapter's end: the page itself, one still on its way, or nothing that could be loaded. */
export type StripEnd = 'shown' | 'loading' | 'lost'

/**
 * Whether a chapter's end counts as reached by what was shown there: its last page, or the one before when only
 * the last cannot be loaded. Without it a lost connection would finish a chapter nobody saw the end of.
 */
export function endOfPart(
  { start, count }: FlatPart,
  drawn: (index: number) => boolean,
  failed: (index: number) => boolean,
  offline: boolean,
): StripEnd {
  const last = start + count - 1
  if (count === 0) return 'loading'
  if (drawn(last)) return 'shown'
  if (!failed(last)) return 'loading'
  return !offline && count > 1 && drawn(last - 1) ? 'shown' : 'lost'
}

/** The scroll range the present chapter's own jumps keep to: its start at the top of the screen to its end at the bottom. */
export function clampToChapter(top: number, start: number, end: number, height: number): number {
  const last = end - height
  // Shorter than the screen: in the middle of it, so no other chapter is.
  if (last < start) return (start + last) / 2
  return Math.min(last, Math.max(start, top))
}
