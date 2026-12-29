import type { HomeReadingItem } from '../../api/hooks'
import { leftAWhile } from './heroMoment'

export type NextUpFilter = 'all' | 'near' | 'left'

/** An evening or two finishes this many. */
const NEARLY = 20

/** Next up under each of its filters. Nearly caught up starts with the fewest unread; the others keep the order of last read. */
export function nextUpLists(items: HomeReadingItem[], now = Date.now()): Record<NextUpFilter, HomeReadingItem[]> {
  return {
    all: items,
    near: items.filter((i) => i.unreadChapters <= NEARLY).sort((a, b) => a.unreadChapters - b.unreadChapters),
    left: items.filter((i) => leftAWhile(i, now)),
  }
}
