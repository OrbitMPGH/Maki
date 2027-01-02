import { memo, useLayoutEffect, useRef, useState, type ReactNode, type Ref } from 'react'
import { Link } from 'react-router-dom'
import { Trans, useLingui } from '@lingui/react/macro'
import { IconAffiliate } from '../lib/icons'
import {
  useRootFolders,
  useSeriesDetail,
  useSeriesIdLookup,
  useUiSettings,
  type RecommendationItem,
} from '../api/hooks'
import { STORY_RELATIONS, useSeriesStory, type SeriesStoryItem } from '../api/seriesStory'
import { SERIES_SOURCE } from '../api/shortlist'
import { LazyDiscoverDetailModal } from './discover/LazyDiscoverDetailModal'
import { LightBadge } from './series/lightMantine'
import { Rail } from './ui/Rail'
import { useWideCards } from './ui/railPairs'
import { SectionHeader } from './ui/SectionHeader'
import { CatalogueWideCard, ReadFoot, WideCard, WideCards, wideCover } from './ui/WideCard'

/**
 * The works MangaBaka links to this series. With a prequel, a sequel or a main story they are the
 * whole story in reading order, this series in its place; with side stories and spin-offs alone
 * there is no order to show, so the row keeps to those, and one or two of them share a row with the
 * rail that follows (`SeriesRails`).
 *
 * Hideable from Settings, along with its sibling SimilarSeriesSection; the setting also gates the
 * query, so a hidden row costs no request.
 */
export const RelatedSeriesSection = memo(function RelatedSeriesSection({ seriesId }: { seriesId: number }) {
  const { data: ui } = useUiSettings()
  // `!== false` rather than a truthiness check: while the settings query is in flight the row should
  // behave as it will once it lands (on, the default) instead of mounting a moment later.
  const enabled = ui?.seriesSections?.related !== false
  const { data: story } = useSeriesStory(seriesId, enabled)
  const { data: rootFolders } = useRootFolders()
  const seriesIdFor = useSeriesIdLookup()
  const [detailItem, setDetailItem] = useState<RecommendationItem | null>(null)
  const hereRef = useRef<HTMLDivElement>(null)
  const { t, i18n } = useLingui()

  const items = story?.whole ? story.items : (story?.items.filter((item) => !item.here) ?? [])
  const shown = enabled && items.length > 0
  const wide = useWideCards(items.length) && !story?.whole
  const coverWidth = wide ? wideCover(items.length) : undefined

  // A long story starts at the series you are on, not at a prequel far before it. Only the rail moves.
  useLayoutEffect(() => {
    const here = hereRef.current
    const rail = here?.closest<HTMLElement>('.discover-rail')
    if (!here || !rail) return
    const card = here.getBoundingClientRect()
    const box = rail.getBoundingClientRect()
    rail.scrollBy({ left: (card.left + card.right - box.left - box.right) / 2, behavior: 'instant' })
  }, [shown])

  if (!shown && !detailItem) return null

  const cards: ReactNode = items.map((item) =>
    item.here ? (
      <HereCard key="here" ref={hereRef} seriesId={seriesId} item={item} />
    ) : item.item ? (
      <CatalogueWideCard
        key={item.item.providerId}
        kicker={i18n._(STORY_RELATIONS[item.relation])}
        item={item.item}
        coverWidth={coverWidth}
        savedFrom={SERIES_SOURCE}
        offer
        onOpen={setDetailItem}
      />
    ) : (
      <WideCard
        key={item.seriesId}
        kicker={i18n._(STORY_RELATIONS[item.relation])}
        cover={item.coverUrl}
        coverWidth={coverWidth}
        title={
          <Link className="wide-card-open" to={`/series/${item.seriesId}`}>
            {item.title}
          </Link>
        }
        foot={<ReadFoot read={item.read ?? 0} readable={item.readable ?? 0} />}
      />
    ),
  )

  return (
    <>
      {shown && (
        <>
          <SectionHeader icon={IconAffiliate} title={story?.whole ? t`The whole story` : t`Related series`} />
          {wide ? (
            <WideCards>{cards}</WideCards>
          ) : (
            <Rail className="story-rail" role="list">
              {cards}
            </Rail>
          )}
        </>
      )}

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

/** This series. Its figures come from the page, so they follow a chapter marked read below the row. */
function HereCard({ seriesId, item, ref }: { seriesId: number; item: SeriesStoryItem; ref: Ref<HTMLDivElement> }) {
  const { i18n } = useLingui()
  const { data: series } = useSeriesDetail(seriesId)
  return (
    <WideCard
      ref={ref}
      here
      kicker={i18n._(STORY_RELATIONS[item.relation])}
      cover={series?.coverUrl ?? item.coverUrl}
      title={series?.displayTitle ?? item.title}
      badge={
        <LightBadge color="var(--brand)">
          <Trans>You are here</Trans>
        </LightBadge>
      }
      foot={
        <ReadFoot
          read={series?.progressRead ?? item.read ?? 0}
          readable={series?.progressReadable ?? item.readable ?? 0}
        />
      }
    />
  )
}

