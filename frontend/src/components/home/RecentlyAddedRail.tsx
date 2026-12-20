import { memo, type CSSProperties } from 'react'
import { Link, useNavigate } from 'react-router-dom'
import { IconBookFilled } from '../../lib/icons'
import type { HomeRecentSeriesItem } from '../../api/hooks'
import { Rail } from '../ui/Rail'
import { coverSrcSet, RAIL_CARD_SIZES } from '../../lib/coverSrcSet'
import { coverChapterLabel } from '../../lib/chapterLabel'
import { relativeTime } from '../ui/time'
import { useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import { fadeInImage } from '../../lib/useImageReveal'

export const RecentlyAddedRail = memo(function RecentlyAddedRail({ items }: { items: HomeRecentSeriesItem[] }) {
  return (
    <Rail>
      {items.map((item) => (
        <div key={item.seriesId} className="discover-rail-item reading-card" style={item.coverAccent ? ({ '--series-accent': item.coverAccent } as CSSProperties) : undefined}>
          <RecentCard item={item} />
          {item.readChapterId != null && <ReadNextButton chapterId={item.readChapterId} seriesTitle={item.seriesTitle} />}
        </div>
      ))}
    </Rail>
  )
})

function ReadNextButton({ chapterId, seriesTitle }: { chapterId: number; seriesTitle: string }) {
  const navigate = useNavigate()
  const { t } = useLingui()
  return (
    <button type="button" className="home-read-button" data-tip={t`Read next chapter`} aria-label={t`Read next chapter: ${seriesTitle}`} onClick={() => navigate(`/read/${chapterId}`)}>
      <IconBookFilled size={10} />
    </button>
  )
}
const RecentCard = memo(function RecentCard({ item }: { item: HomeRecentSeriesItem }) {
  const { newChapterCount } = item
  return (
    <Link to={`/series/${item.seriesId}`} className="cover-card">
      <div className="cover-poster">
        {item.coverUrl ? (<img {...fadeInImage} src={item.coverUrl} srcSet={coverSrcSet(item.coverUrl)} sizes={RAIL_CARD_SIZES} alt="" loading="lazy" decoding="async" />) : (<div className="cover-placeholder" aria-hidden>{item.seriesTitle}</div>)}
        <div className="cover-scrim" />
        <div className="cover-corners">
          {item.newestChapterLabel && (
            <div className="cover-corner cover-corner-left">
              <span className="cover-chapter" title={item.newestChapterLabel}> <span>{coverChapterLabel(item.newestChapterLabel)}</span> </span>
            </div>
          )}
        </div>
        <div className="cover-meta">
          <span className="cover-title" title={item.seriesTitle}> {item.seriesTitle} </span>
          <div className="cover-row">
            <span>{relativeTime(item.addedAt, 'narrow')}</span>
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
