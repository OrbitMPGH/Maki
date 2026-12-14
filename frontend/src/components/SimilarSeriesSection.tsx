import { useMemo, useState } from 'react'
import { IconIntersect } from '../lib/icons'
import { useLingui } from '@lingui/react/macro'
import {
  recommendationStub,
  useRootFolders,
  useSeriesDetail,
  useSeriesIdLookup,
  useSeriesRelated,
  useSeriesSimilar,
  useUiSettings,
  type RecommendationItem,
} from '../api/hooks'
import { LazyDiscoverDetailModal } from './discover/LazyDiscoverDetailModal'
import { EngineRailRow } from './ui/DiscoverRail'
import { SERIES_SOURCE } from '../api/shortlist'
import { SectionHeader } from './ui/SectionHeader'

/**
 * Series that feel like this one, scored by the semantic recommender with this series as its only
 * seed. Sits below RelatedSeriesSection and answers the other half of the question: that rail shows
 * relations MangaBaka has declared, this one shows titles nobody has linked but that read alike.
 *
 * Unlike the other rails this one keeps the per-card reason line, because "why is this here" has no
 * other answer — there is no relation to name, only the tags and genres the pick shares with the seed.
 *
 * Renders nothing when the setting is off, when the series has no MangaBaka id, or when the embedding
 * index isn't built; the setting also gates the query, so a hidden rail costs no request.
 */
export function SimilarSeriesSection({ seriesId }: { seriesId: number }) {
  const { data: ui } = useUiSettings()
  // `!== false` rather than a truthiness check: while the settings query is in flight the rail should
  // behave as it will once it lands (on, the default) instead of mounting a moment later.
  const enabled = ui?.seriesSections?.similar !== false
  const { data: similar } = useSeriesSimilar(seriesId, enabled)
  // A sequel already in the Related rail above is not shown again here. Same query, so no request.
  const relatedOn = ui?.seriesSections?.related !== false
  const { data: related } = useSeriesRelated(seriesId, enabled && relatedOn)
  const picks = useMemo(() => {
    if (!similar || !related?.length) return similar
    const shown = new Set(related.map((r) => r.providerId))
    return similar.filter((s) => !shown.has(s.providerId))
  }, [similar, related])
  const { data: rootFolders } = useRootFolders()
  const seriesIdFor = useSeriesIdLookup()
  const [detailItem, setDetailItem] = useState<RecommendationItem | null>(null)
  const { t } = useLingui()
  // This series is the first stop of any trail started from the rail, so the modal can show it and
  // close back to this page when it is picked.
  const { data: series } = useSeriesDetail(seriesId)
  const origin = useMemo<RecommendationItem | null>(
    () =>
      series?.mangaBakaId
        ? {
            ...recommendationStub(String(series.mangaBakaId)),
            title: series.displayTitle,
            coverUrl: series.coverUrl,
            thumbUrl: series.coverUrl,
          }
        : null,
    [series?.mangaBakaId, series?.displayTitle, series?.coverUrl],
  )

  if (!enabled || !picks || picks.length === 0) return null

  return (
    <>
      <SectionHeader icon={IconIntersect} title={t`More like this`} />
      <EngineRailRow items={picks} seriesIdFor={seriesIdFor} onOpen={setDetailItem} savedFrom={SERIES_SOURCE} />

      <LazyDiscoverDetailModal
        item={detailItem}
        feedbackContext={{ surface: 'similar' }}
        inLibrarySeriesId={detailItem ? seriesIdFor(detailItem) : null}
        rootFolders={rootFolders}
        onClose={() => setDetailItem(null)}
        savedFrom={SERIES_SOURCE}
        trailOrigin={origin}
      />
    </>
  )
}
