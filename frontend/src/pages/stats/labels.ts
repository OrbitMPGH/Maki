import { useCallback } from 'react'
import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { CONTENT_RATING_LABELS as RATING_LABELS } from '../../api/hooks'
import { TYPE_LABELS as BASE_TYPE_LABELS } from '../../components/CatalogueFilters'
import { useLabel } from '../../i18n-context'

export { GENRE_LABELS } from '../../components/CatalogueFilters'

export const TYPE_LABELS: Record<string, MessageDescriptor> = { ...BASE_TYPE_LABELS, unknown: msg`Unknown` }
export const CONTENT_RATING_LABELS: Record<string, MessageDescriptor> = { ...RATING_LABELS, unknown: msg`Unrated` }
export const PROTOCOL_LABELS: Record<string, MessageDescriptor> = {
  scraper: msg`Scraper`,
  torrent: msg`Torrent`,
  unknown: msg`Unknown source`,
}
export const STATUS_LABELS: Record<string, MessageDescriptor> = {
  ongoing: msg`Ongoing`,
  completed: msg`Completed`,
  hiatus: msg`Hiatus`,
  cancelled: msg`Cancelled`,
  unknown: msg`Unknown`,
}

export function useNameLabel(): (table: Record<string, MessageDescriptor>, name: string) => string {
  const label = useLabel()
  return useCallback(
    (table, name) => {
      const descriptor = table[name] ?? table[name.toLowerCase()]
      return descriptor ? label(descriptor) : name
    },
    [label],
  )
}
