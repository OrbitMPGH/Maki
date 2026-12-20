import type { HomeReadingItem } from '../../api/hooks'
import { ReadingRail } from './ReadingRail'

export function ContinueRail({ items }: { items: HomeReadingItem[] }) { return <ReadingRail items={items} /> }
