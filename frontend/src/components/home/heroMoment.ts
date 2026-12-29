import type { HomeReadingItem } from '../../api/hooks'

/** How long a series rests before Home stops calling its next chapter simply the next one. */
const AWAY_MS = 30 * 24 * 60 * 60 * 1000

/**
 * What the Continue reading card is about: a chapter left part-way (`resume`), one that came in since
 * the reader was last here (`new`), the next one after a month away (`away`), or just the next one.
 * Waiting a month for a chapter is not being away, so `new` is asked first.
 */
export type HeroMoment = 'resume' | 'new' | 'away' | 'next'

export function heroMoment(item: Pick<HomeReadingItem, 'page' | 'lastReadAt' | 'arrivedAt'>, now = Date.now()): HeroMoment {
  // Page 0 means the chapter was never opened.
  if (item.page > 0) return 'resume'
  const lastRead = Date.parse(item.lastReadAt)
  if (item.arrivedAt && Date.parse(item.arrivedAt) > lastRead) return 'new'
  return now - lastRead >= AWAY_MS ? 'away' : 'next'
}

/** Nothing read for a month, though there was a chapter to read all that time. */
export function leftAWhile(item: Pick<HomeReadingItem, 'lastReadAt' | 'arrivedAt'>, now = Date.now()): boolean {
  return now - Math.max(Date.parse(item.lastReadAt), item.arrivedAt ? Date.parse(item.arrivedAt) : 0) >= AWAY_MS
}
