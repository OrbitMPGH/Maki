import type { ReactNode } from 'react'
import { useLingui } from '@lingui/react/macro'
import { t as now } from '@lingui/core/macro'
import type { QueueItemDto } from '../../api/types'
import { ListError } from '../../components/ui/ListState'

/** Chapter chips, one cluster per run of chapters from the same volume. */
export function ChapterClusters({ items, chip }: { items: QueueItemDto[]; chip: (item: QueueItemDto) => ReactNode }) {
  const clusters: { volume: number | null; items: QueueItemDto[] }[] = []
  for (const item of items) {
    const last = clusters[clusters.length - 1]
    if (last && last.volume === item.chapterVolume) last.items.push(item)
    else clusters.push({ volume: item.chapterVolume, items: [item] })
  }
  return clusters.map((cluster) => (
    <div key={cluster.items[0].id} className="history-run-segment">
      {cluster.volume !== null && <span className="history-run-volume">{now`Vol. ${cluster.volume}`}</span>}
      {cluster.items.map(chip)}
    </div>
  ))
}

/** What a section shows in place of its skeleton once its first fetch has failed. */
export function LoadFailed({ query }: { query: { error: unknown; isRefetching: boolean; refetch: () => unknown } }) {
  const { t } = useLingui()
  return (
    <ListError title={t`Couldn't load this section`} error={query.error} onRetry={query.refetch} retrying={query.isRefetching} />
  )
}
