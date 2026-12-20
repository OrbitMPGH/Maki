import { useMemo } from 'react'
import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { useSources } from './api/hooks'
import { useLabel } from './i18n-context'

const SPECIAL_SOURCE_LABELS: Record<string, MessageDescriptor> = { import: msg`Imported`, rescan: msg`Rescan`, torrent: msg`Torrent`, Manual: msg`Manual`, '?': msg`Unresolved`, }

/**
 * Display name for a raw source/origin key, as it shows up on download-queue rows, the series
 * Sources table and the library's "Downloaded from" facet: a registered source's `displayName`,
 * one of the sentinels above, `Torrent (<indexer>)` for a grabbed release, or the raw key itself
 * when nothing matches (a source since removed from the registry still has to show something).
 */
export function useSourceLabel(enabled = true): (key: string) => string {
  const { data: sources } = useSources(enabled)
  const renderLabel = useLabel()
  return useMemo(() => {
    return (key: string) => {
      const known = sources?.find((s) => s.name === key)?.displayName
      if (known) return known
      if (key.startsWith('torrent:')) {
        const indexer = key.slice('torrent:'.length)
        if (indexer) return renderLabel(msg`Torrent (${indexer})`)
        return renderLabel(SPECIAL_SOURCE_LABELS.torrent)
      }
      return renderLabel(SPECIAL_SOURCE_LABELS[key] ?? key)
    }
  }, [sources, renderLabel])
}
