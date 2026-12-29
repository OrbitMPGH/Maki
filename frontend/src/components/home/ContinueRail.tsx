import type { HomeReadingItem } from '../../api/hooks'
import { ReadingRail } from './ReadingRail'

/** Continue reading with its hero switched off: the same `ReadingRail` every other caller renders. */
export function ContinueRail({ items }: { items: HomeReadingItem[] }) {
  return <ReadingRail items={items} />
}
