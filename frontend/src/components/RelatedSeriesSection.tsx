import { memo, useState } from 'react'
import { IconAffiliate } from '../lib/icons'
import { useLingui } from '@lingui/react/macro'
import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import {
  useRootFolders,
  useSeriesIdLookup,
  useSeriesRelated,
  useUiSettings,
  type RecommendationItem,
} from '../api/hooks'
import { LazyDiscoverDetailModal } from './discover/LazyDiscoverDetailModal'
import { DiscoverRailRow } from './ui/DiscoverRail'
import { SERIES_SOURCE } from '../api/shortlist'
import { SectionHeader } from './ui/SectionHeader'

/** How each card relates to this series. The rail is this series' own, so the label skips its name. */
const RELATION_LABELS: Record<string, MessageDescriptor> = {
  Sequel: msg`Sequel`,
  Prequel: msg`Prequel`,
  'Spin-off': msg`Spin-off`,
  'Side story': msg`Side story`,
  'Main story': msg`Main story`,
}

/**
 * Sequels/prequels/spin-offs/side stories of this series that aren't already in the library,
 * for easy adding per the backlog item. Reuses Discover's rail + detail-modal add flow so the
 * card look and the Add affordance stay one thing, not two.
 *
 * Hideable from Settings, along with its sibling SimilarSeriesSection; the setting also gates the
 * query, so a hidden rail costs no request.
 */
export const RelatedSeriesSection = memo(function RelatedSeriesSection({ seriesId }: { seriesId: number }) {
  const { data: ui } = useUiSettings()
  // `!== false` rather than a truthiness check: while the settings query is in flight the rail should
  // behave as it will once it lands (on, the default) instead of mounting a moment later.
  const enabled = ui?.seriesSections?.related !== false
  const { data: related } = useSeriesRelated(seriesId, enabled)
  const { data: rootFolders } = useRootFolders()
  const seriesIdFor = useSeriesIdLookup()
  const [detailItem, setDetailItem] = useState<RecommendationItem | null>(null)
  const { t, i18n } = useLingui()

  if (!enabled || !related || related.length === 0) return null
  const relationOf = (item: RecommendationItem) => {
    const label = item.relationKind ? RELATION_LABELS[item.relationKind] : undefined
    return label ? i18n._(label) : null
  }

  return (
    <>
      <SectionHeader icon={IconAffiliate} title={t`Related series`} />
      <DiscoverRailRow
        items={related}
        seriesIdFor={seriesIdFor}
        onOpen={setDetailItem}
        savedFrom={SERIES_SOURCE}
        reasonOf={relationOf}
      />

      <LazyDiscoverDetailModal
        item={detailItem}
        feedbackContext={{ surface: 'related' }}
        inLibrarySeriesId={detailItem ? seriesIdFor(detailItem) : null}
        rootFolders={rootFolders}
        onClose={() => setDetailItem(null)}
        savedFrom={SERIES_SOURCE}
      />
    </>
  )
})
