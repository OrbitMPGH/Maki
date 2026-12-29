import { memo, useLayoutEffect, useRef, useState, type ReactNode, type Ref } from 'react'
import { Link } from 'react-router-dom'
import { Button } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { IconAffiliate, IconBookmark, IconBookmarkFilled, IconPlus } from '../lib/icons'
import {
  useRootFolders,
  useSeriesDetail,
  useSeriesIdLookup,
  useUiSettings,
  type RecommendationItem,
} from '../api/hooks'
import { STORY_RELATIONS, useSeriesStory, type SeriesStoryItem, type StoryRelation } from '../api/seriesStory'
import { SERIES_SOURCE } from '../api/shortlist'
import { useAuth } from '../auth/AuthProvider'
import { LazyDiscoverDetailModal } from './discover/LazyDiscoverDetailModal'
import { useShortlistToggle } from './discover/shortlistActions'
import { LightBadge } from './series/lightMantine'
import { ProgressBar } from './ui/ProgressBar'
import { Rail } from './ui/Rail'
import { SectionHeader } from './ui/SectionHeader'
import { Thumb } from './ui/Thumb'

/**
 * The works MangaBaka links to this series. With a prequel, a sequel or a main story they are the
 * whole story in reading order, this series in its place; with side stories and spin-offs alone
 * there is no order to show, so the row keeps to those.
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
  const { t } = useLingui()

  const items = story?.whole ? story.items : (story?.items.filter((item) => !item.here) ?? [])
  const shown = enabled && items.length > 0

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

  return (
    <>
      {shown && (
        <>
          <SectionHeader icon={IconAffiliate} title={story?.whole ? t`The whole story` : t`Related series`} />
          <Rail className="story-rail" role="list">
            {items.map((item) =>
              item.here ? (
                <HereCard key="here" ref={hereRef} seriesId={seriesId} item={item} />
              ) : item.item ? (
                <OfferCard
                  key={item.item.providerId}
                  relation={item.relation}
                  item={item.item}
                  onOpen={setDetailItem}
                />
              ) : (
                <StoryCard
                  key={item.seriesId}
                  relation={item.relation}
                  cover={item.coverUrl}
                  title={
                    <Link className="story-card-open" to={`/series/${item.seriesId}`}>
                      {item.title}
                    </Link>
                  }
                  foot={<ReadFoot read={item.read ?? 0} readable={item.readable ?? 0} />}
                />
              ),
            )}
          </Rail>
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

function StoryCard({
  relation,
  cover,
  thumbHash,
  title,
  badge,
  foot,
  here,
  ref,
}: {
  relation: StoryRelation
  cover: string | null | undefined
  thumbHash?: string | null
  title: ReactNode
  badge?: ReactNode
  foot: ReactNode
  here?: boolean
  ref?: Ref<HTMLDivElement>
}) {
  const { i18n } = useLingui()
  return (
    <div ref={ref} className="story-card" role="listitem" data-here={here || undefined} aria-current={here || undefined}>
      <Thumb src={cover} width={72} size="lg" thumbHash={thumbHash} />
      <div className="story-card-body">
        <div className="story-card-head">
          <span>{i18n._(STORY_RELATIONS[relation])}</span>
          {badge}
        </div>
        <div className="story-card-title">{title}</div>
        {foot}
      </div>
    </div>
  )
}

/** This series. Its figures come from the page, so they follow a chapter marked read below the row. */
function HereCard({ seriesId, item, ref }: { seriesId: number; item: SeriesStoryItem; ref: Ref<HTMLDivElement> }) {
  const { data: series } = useSeriesDetail(seriesId)
  return (
    <StoryCard
      ref={ref}
      here
      relation={item.relation}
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

function ReadFoot({ read, readable }: { read: number; readable: number }) {
  return (
    <div className="story-card-foot" data-progress>
      {readable > 0 ? (
        <>
          <span>
            <Trans>
              Read {read} of {readable}
            </Trans>
          </span>
          <ProgressBar kind="read" value={read} max={readable} />
        </>
      ) : (
        <span>
          <Trans>No chapters on disk</Trans>
        </span>
      )}
    </div>
  )
}

/** A work that is not in the library. Everything on it opens the details window, where it is added. */
function OfferCard({
  relation,
  item,
  onOpen,
}: {
  relation: StoryRelation
  item: RecommendationItem
  onOpen: (item: RecommendationItem) => void
}) {
  const { t } = useLingui()
  const { can } = useAuth()
  const { title, year, totalChapters } = item
  const cover = item.thumbUrl ?? item.thumbUrlHiDpi ?? item.coverUrl
  const { saved, usable, toggle } = useShortlistToggle(item.providerId, title, SERIES_SOURCE, cover)
  const canAdd = can('AddSeries')
  return (
    <StoryCard
      relation={relation}
      cover={cover}
      thumbHash={item.thumbHash}
      title={
        <button type="button" className="story-card-open" onClick={() => onOpen(item)}>
          {title}
        </button>
      }
      foot={
        <div className="story-card-foot">
          <span>
            {year}
            {year && totalChapters ? ' · ' : null}
            {totalChapters ? <Trans>{totalChapters} ch.</Trans> : null}
          </span>
          <span className="story-card-actions">
            {usable && (
              <button
                type="button"
                className="row-shortlist"
                aria-pressed={saved}
                aria-label={saved ? t`Remove ${title} from your shortlist` : t`Shortlist ${title}`}
                data-tip={saved ? t`Remove from shortlist` : t`Shortlist`}
                onClick={toggle}
              >
                {saved ? <IconBookmarkFilled size={16} /> : <IconBookmark size={16} />}
              </button>
            )}
            <Button
              size="compact-sm"
              variant="light"
              leftSection={canAdd ? <IconPlus size={16} /> : undefined}
              aria-label={canAdd ? t`Add ${title}` : t`Request ${title}`}
              onClick={() => onOpen(item)}
            >
              {canAdd ? <Trans>Add</Trans> : <Trans>Request</Trans>}
            </Button>
          </span>
        </div>
      }
    />
  )
}
