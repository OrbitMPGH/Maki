import { useMemo, useState } from 'react'
import { IconIntersect } from '../lib/icons'
import { useLingui } from '@lingui/react/macro'
import {
  recommendationStub, useRootFolders, useSeriesDetail, useSeriesIdLookup, useSeriesRelated, useSeriesSimilar, useUiSettings,
  type RecommendationItem,
} from '../api/hooks'
import { LazyDiscoverDetailModal } from './discover/LazyDiscoverDetailModal'
import { EngineRailRow } from './ui/DiscoverRail'
import { SERIES_SOURCE } from '../api/shortlist'
import { SectionHeader } from './ui/SectionHeader'

export function SimilarSeriesSection({ seriesId }: { seriesId: number }) {
  const { data: ui } = useUiSettings()
  const enabled = ui?.seriesSections?.similar !== false
  const { data: similar } = useSeriesSimilar(seriesId, enabled)
  const relatedOn = ui?.seriesSections?.related !== false
  const { data: related, isPending: relatedPending } = useSeriesRelated(seriesId, enabled && relatedOn)
  const picks = useMemo(() => {
    if (!similar || !relatedOn || !related?.length) return similar
    const shown = new Set(related.map((r) => r.providerId))
    return similar.filter((s) => !shown.has(s.providerId))
  }, [similar, related, relatedOn])
  const { data: rootFolders } = useRootFolders()
  const seriesIdFor = useSeriesIdLookup()
  const [detailItem, setDetailItem] = useState<RecommendationItem | null>(null)
  const { t } = useLingui()
  const { data: series } = useSeriesDetail(seriesId)
  const origin = useMemo<RecommendationItem | null>(
    () => series?.mangaBakaId ? { ...recommendationStub(String(series.mangaBakaId)), title: series.displayTitle, coverUrl: series.coverUrl, thumbUrl: series.coverUrl } : null,
    [series?.mangaBakaId, series?.displayTitle, series?.coverUrl],
  )
  const showRail = enabled && !(relatedOn && relatedPending) && !!picks && picks.length > 0
  if (!showRail && !detailItem) return null
  return (
    <>
      {showRail && (
        <><SectionHeader icon={IconIntersect} title={t`More like this`} /><EngineRailRow items={picks} seriesIdFor={seriesIdFor} onOpen={setDetailItem} savedFrom={SERIES_SOURCE} /></>
      )}
      <LazyDiscoverDetailModal
        item={detailItem} feedbackContext={{ surface: 'similar' }} inLibrarySeriesId={detailItem ? seriesIdFor(detailItem) : null}
        rootFolders={rootFolders} onClose={() => setDetailItem(null)} savedFrom={SERIES_SOURCE} trailOrigin={origin}
      />
    </>
  )
}
