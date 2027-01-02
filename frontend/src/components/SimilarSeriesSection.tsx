import { memo, useMemo, useState } from 'react'
import { IconIntersect } from '../lib/icons'
import { useLingui } from '@lingui/react/macro'
import {
  recommendationStub,
  useRootFolders,
  useSeriesDetail,
  useSeriesIdLookup,
  useSeriesSimilar,
  useUiSettings,
  type RecommendationItem,
} from '../api/hooks'
import { useSeriesStory } from '../api/seriesStory'
import { LazyDiscoverDetailModal } from './discover/LazyDiscoverDetailModal'
import { EngineRailRow } from './ui/DiscoverRail'
import { SERIES_SOURCE } from '../api/shortlist'
import { SectionHeader } from './ui/SectionHeader'

/** The titles the row holds, undefined while it loads and null where it is switched off or has none. */
export function useSimilarPicks(seriesId: number): RecommendationItem[] | null | undefined {
  const { data: ui } = useUiSettings()
  // `!== false` rather than a truthiness check: while the settings query is in flight the rail should
  // behave as it will once it lands (on, the default) instead of mounting a moment later.
  const enabled = ui?.seriesSections?.similar !== false
  const { data: similar, isPending } = useSeriesSimilar(seriesId, enabled)
  // A sequel already in the row above is not shown again here. Same query, so no request.
  const relatedOn = ui?.seriesSections?.related !== false
  // A disabled query still hands back cached data, so the filter checks the setting itself. While
  // that row loads, this rail waits, so a duplicate never shows and then vanishes.
  const { data: story, isPending: relatedPending } = useSeriesStory(seriesId, enabled && relatedOn)
  return useMemo(() => {
    if (!enabled) return null
    if (isPending || (relatedOn && relatedPending)) return undefined
    if (!similar || !relatedOn || !story?.items.length) return similar ?? null
    const shown = new Set(story.items.map((s) => s.item?.providerId))
    return similar.filter((s) => !shown.has(s.providerId))
  }, [enabled, isPending, relatedPending, similar, story, relatedOn])
}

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
export const SimilarSeriesSection = memo(function SimilarSeriesSection({ seriesId }: { seriesId: number }) {
  const picks = useSimilarPicks(seriesId)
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

  const showRail = !!picks && picks.length > 0
  // The modal stays mounted while a pick is open, so a rail that empties under it does not close it.
  if (!showRail && !detailItem) return null

  return (
    <>
      {showRail && (
        <>
          <SectionHeader icon={IconIntersect} title={t`More like this`} />
          <EngineRailRow items={picks} seriesIdFor={seriesIdFor} onOpen={setDetailItem} savedFrom={SERIES_SOURCE} />
        </>
      )}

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
})
