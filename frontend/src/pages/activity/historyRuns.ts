import { plural } from '@lingui/core/macro'
import { queueItemLabel } from '../../api/queue'
import type { QueueHistoryEntryDto, QueueItemDto } from '../../api/types'
import { queueStatusVisual, statusToken } from '../../components/ui/status'
import { chapterRangeLabel } from '../../format'

/** Its oldest row, so a run that is still growing stays the same one. */
export const historyKey = (entry: QueueHistoryEntryDto) => entry.items[entry.items.length - 1].id

function chapterOrder(item: QueueItemDto): number {
  const n = item.chapterNumber === null ? NaN : Number(item.chapterNumber)
  return Number.isFinite(n) ? n : Number.POSITIVE_INFINITY
}

export function byChapter(items: QueueItemDto[]): QueueItemDto[] {
  return [...items].sort((a, b) => chapterOrder(a) - chapterOrder(b) || a.id - b.id)
}

/** Each source in a run with its chapter count, the most used first. */
export function sourceCounts(items: QueueItemDto[]): [string, number][] {
  const counts = new Map<string, number>()
  for (const item of items) counts.set(item.sourceName, (counts.get(item.sourceName) ?? 0) + 1)
  return [...counts].sort((a, b) => b[1] - a[1] || a[0].localeCompare(b[0]))
}

/** "Ch. 109–119" from the lowest and highest numbered chapter in a run. */
export function historyRunRange(items: QueueItemDto[]): string {
  const numbered = byChapter(items).filter((item) => item.chapterNumber !== null)
  if (numbered.length === 0) return queueItemLabel(items[0])
  return chapterRangeLabel(numbered[0].chapterNumber!, numbered[numbered.length - 1].chapterNumber!)
}

/** "11 completed", or for a run of upgrades what each one came to. Rows in a run share a status. */
export function historyRunStatus(items: QueueItemDto[]): { tone: string; text: string } {
  const count = items.length
  if (items[0].status === 'Cancelled') {
    return { tone: statusToken(queueStatusVisual('Cancelled').color), text: plural(count, { one: '# cancelled', other: '# cancelled' }) }
  }
  if (!items[0].upgrade) {
    return { tone: 'ok', text: plural(count, { one: '# completed', other: '# completed' }) }
  }
  const applied = items.filter((item) => item.upgrade?.outcome === 'applied').length
  const rejected = items.filter((item) => item.upgrade?.outcome === 'rejected').length
  const other = count - applied - rejected
  const parts = [
    applied > 0 && plural(applied, { one: '# upgraded', other: '# upgraded' }),
    rejected > 0 && plural(rejected, { one: '# not upgraded', other: '# not upgraded' }),
    other > 0 && plural(other, { one: '# completed', other: '# completed' }),
  ].filter((part): part is string => !!part)
  return { tone: rejected > 0 ? 'warn' : 'ok', text: parts.join(', ') }
}

/** Whether an applied upgrade can still be put back, and by which id. Null for anything else. */
export function revertOf({ upgrade }: QueueItemDto): { state: 'open' | 'reverted' | 'gone'; group: string | null; row: number | null } | null {
  if (upgrade?.outcome !== 'applied' || (upgrade.historyId == null && upgrade.historyGroupId == null)) return null
  return {
    state: upgrade.reverted ? 'reverted' : upgrade.trashAvailable ? 'open' : 'gone',
    group: upgrade.historyGroupId,
    row: upgrade.historyId,
  }
}
