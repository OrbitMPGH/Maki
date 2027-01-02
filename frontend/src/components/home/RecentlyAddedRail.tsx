import { memo, type CSSProperties } from 'react'
import { Link, useNavigate } from 'react-router-dom'
import { Button } from '@mantine/core'
import { IconBookFilled } from '../../lib/icons'
import type { HomeRecentSeriesItem } from '../../api/hooks'
import { Rail } from '../ui/Rail'
import { RailEndCard } from '../ui/RailEndCard'
import { useWideCards } from '../ui/railPairs'
import { WideCard, WideCards, wideCover } from '../ui/WideCard'
import { coverSrcSet, RAIL_CARD_SIZES } from '../../lib/coverSrcSet'
import { coverWaitStyle } from '../../lib/thumbhash'
import { coverChapterLabel } from '../../lib/chapterLabel'
import { relativeTime } from '../ui/time'
import { Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import { fadeInImage } from '../../lib/useImageReveal'

export const RECENT_FULL_LIST = '/library?sort=downloaded'

/**
 * Horizontal rail of series that recently gained chapters to read. Cards go to the series page;
 * the small Read button jumps straight into the next unread chapter. The full list is the Library by
 * its newest chapter on disk.
 */
export const RecentlyAddedRail = memo(function RecentlyAddedRail({ items }: { items: HomeRecentSeriesItem[] }) {
  const { t } = useLingui()
  if (useWideCards(items.length)) {
    return (
      <WideCards>
        {items.map((item) => (
          <RecentWideCard key={item.seriesId} item={item} coverWidth={wideCover(items.length)} />
        ))}
      </WideCards>
    )
  }
  return (
    <Rail end={<RailEndCard of={t`Recently added`} items={items} order={t`Last downloaded`} to={RECENT_FULL_LIST} />}>
      {items.map((item) => (
        <div
          key={item.seriesId}
          className="discover-rail-item reading-card"
          style={item.coverAccent ? ({ '--series-accent': item.coverAccent } as CSSProperties) : undefined}
        >
          <RecentCard item={item} />
          {item.readChapterId != null && <ReadNextButton chapterId={item.readChapterId} seriesTitle={item.seriesTitle} />}
        </div>
      ))}
    </Rail>
  )
})

/** One of one or two, beside another rail. */
function RecentWideCard({ item, coverWidth }: { item: HomeRecentSeriesItem; coverWidth: number }) {
  const { t } = useLingui()
  const { newChapterCount, seriesTitle } = item
  return (
    <WideCard
      kicker={plural(newChapterCount, { one: '# new chapter to read', other: '# new chapters to read' })}
      cover={item.coverUrl}
      coverWidth={coverWidth}
      title={
        <Link className="wide-card-open" to={`/series/${item.seriesId}`}>
          {seriesTitle}
        </Link>
      }
      foot={
        <div className="wide-card-foot">
          <span>{[item.newestChapterLabel, relativeTime(item.addedAt, 'narrow')].filter(Boolean).join(' · ')}</span>
          {item.readChapterId != null && (
            <span className="wide-card-actions">
              <Button
                component={Link}
                to={`/read/${item.readChapterId}`}
                size="compact-sm"
                variant="light"
                aria-label={t`Read next chapter: ${seriesTitle}`}
              >
                <Trans>Read</Trans>
              </Button>
            </span>
          )}
        </div>
      }
    />
  )
}

// A sibling of the card link rather than inside it: interactive content nested in an anchor is invalid.
function ReadNextButton({ chapterId, seriesTitle }: { chapterId: number; seriesTitle: string }) {
  const navigate = useNavigate()
  const { t } = useLingui()
  return (
    <button
      type="button"
      className="home-read-button"
      data-read={chapterId}
      data-tip={t`Read next chapter`}
      aria-label={t`Read next chapter: ${seriesTitle}`}
      onClick={() => navigate(`/read/${chapterId}`)}
    >
      <IconBookFilled size={10} />
    </button>
  )
}

// Memoized: `item` keeps its reference across renders, so unrelated Home state does not re-render the cards.
const RecentCard = memo(function RecentCard({ item }: { item: HomeRecentSeriesItem }) {
  const { newChapterCount } = item

  return (
    <Link to={`/series/${item.seriesId}`} className="cover-card">
      <div className="cover-poster" style={coverWaitStyle(item.coverUrl)}>
        {item.coverUrl ? (
          <img
            {...fadeInImage}
            src={item.coverUrl}
            srcSet={coverSrcSet(item.coverUrl)}
            sizes={RAIL_CARD_SIZES}
            alt=""
            loading="lazy"
            decoding="async"
          />
        ) : (
          <div className="cover-placeholder" aria-hidden>{item.seriesTitle}</div>
        )}
        <div className="cover-scrim" />

        <div className="cover-corners">
          {item.newestChapterLabel && (
            <div className="cover-corner cover-corner-left">
              <span className="cover-chapter" data-newest title={item.newestChapterLabel}>
                <span>{coverChapterLabel(item.newestChapterLabel)}</span>
              </span>
            </div>
          )}
        </div>

        <div className="cover-meta">
          <span className="cover-title" title={item.seriesTitle}>
            {item.seriesTitle}
          </span>
          <div className="cover-row">
            <span className="cover-row-count">{relativeTime(item.addedAt, 'narrow')}</span>
            <span
              className="cover-new"
              data-tip={plural(newChapterCount, {
                one: '# new chapter to read',
                other: '# new chapters to read',
              })}
            >
              {plural(newChapterCount, { one: '# new', other: '# new' })}
            </span>
          </div>
        </div>
      </div>
    </Link>
  )
})
