import { memo, useMemo } from 'react'
import { useUiSettings } from '../api/hooks'
import { useSeriesStory } from '../api/seriesStory'
import { RelatedSeriesSection } from './RelatedSeriesSection'
import { SimilarSeriesSection, useSimilarPicks } from './SimilarSeriesSection'
import { RailPair } from './ui/RailPair'

/**
 * The two rails at the end of the series page. One or two related works share their row with "More
 * like this". A whole story in its order always keeps a row of its own.
 */
export const SeriesRails = memo(function SeriesRails({ seriesId }: { seriesId: number }) {
  const { data: ui } = useUiSettings()
  const relatedOn = ui?.seriesSections?.related !== false
  const { data: story, isPending } = useSeriesStory(seriesId, relatedOn)
  const similar = useSimilarPicks(seriesId)
  const holds = useMemo<Parameters<typeof RailPair>[0]['holds']>(() => {
    if ((relatedOn && isPending) || similar === undefined) return undefined
    const related = relatedOn && story && !story.whole ? story.items.filter((item) => !item.here).length : null
    return [{ count: related }, { count: similar?.length ?? 0 }]
  }, [relatedOn, isPending, story, similar])
  return (
    <RailPair
      key={seriesId}
      first={<RelatedSeriesSection seriesId={seriesId} />}
      second={<SimilarSeriesSection seriesId={seriesId} />}
      holds={holds}
    />
  )
})
