import { memo, useCallback, useLayoutEffect, useRef, useState, type CSSProperties } from 'react'
import { Link } from 'react-router-dom'
import { Skeleton, VisuallyHidden } from '@mantine/core'
import { IconBookFilled } from '../../lib/icons'
import { Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import type { HomeReadingItem } from '../../api/hooks'
import { warmReaderCredits } from '../../api/reader'
import { relativeTime } from '../ui/time'
import { Thumb } from '../ui/Thumb'
import { ReadingCardMenu } from './ReadingCardMenu'
import { serverChapterLabel } from '../../format'

/**
 * Next up as a list of rows in a card beside the Continue hero: thumb, title, chapter and recency,
 * and a progress bar with the unread count. The list scrolls inside the card once it runs out of
 * hero, with a fade at whichever end has more. Each row opens its chapter in the reader, like
 * every other reading card.
 */
export function NextUpList({ items }: { items: HomeReadingItem[] }) {
  const { t } = useLingui()
  const listRef = useRef<HTMLDivElement>(null)
  const frame = useRef(0)
  const [reach, setReach] = useState({ up: false, down: false })

  const measure = useCallback(() => {
    const list = listRef.current
    if (!list) return
    const max = list.scrollHeight - list.clientHeight
    const up = list.scrollTop > 1
    const down = max > 1 && list.scrollTop < max - 1
    setReach((prev) => (prev.up === up && prev.down === down ? prev : { up, down }))
  }, [])

  useLayoutEffect(() => {
    measure()
    const list = listRef.current
    if (!list) return
    const schedule = () => {
      cancelAnimationFrame(frame.current)
      frame.current = requestAnimationFrame(measure)
    }
    list.addEventListener('scroll', schedule, { passive: true })
    const resize = new ResizeObserver(schedule)
    resize.observe(list)
    return () => {
      cancelAnimationFrame(frame.current)
      list.removeEventListener('scroll', schedule)
      resize.disconnect()
    }
  }, [measure, items.length])

  return (
    <section className="next-up" aria-label={t`Next up`}>
      <div className="next-up-head">
        <h2 className="next-up-title">
          <Trans>Next up</Trans>
        </h2>
        <span className="next-up-count">{items.length}</span>
      </div>
      <div
        ref={listRef}
        className="next-up-list"
        data-fade-start={reach.up || undefined}
        data-fade-end={reach.down || undefined}
      >
        {items.map((item) => (
          <NextUpRow key={item.chapterId} item={item} />
        ))}
      </div>
    </section>
  )
}

const NextUpRow = memo(function NextUpRow({ item }: { item: HomeReadingItem }) {
  const hasProgress = item.pageCount > 0
  const resumePct = hasProgress ? Math.min(100, (item.page / item.pageCount) * 100) : 0
  const started = item.page > 0
  const lastRead = relativeTime(item.lastReadAt, 'narrow')
  const { seriesTitle, unreadChapters } = item
  const chapterLabel = serverChapterLabel(item.chapterLabel)
  const style = item.coverAccent ? ({ '--series-accent': item.coverAccent } as CSSProperties) : undefined

  return (
    <div className={item.coverAccent ? 'next-up-item has-accent' : 'next-up-item'} style={style}>
      <Link
        to={`/read/${item.chapterId}`}
        className="next-up-row"
        onPointerEnter={() => warmReaderCredits(item.chapterId)}
        onFocus={() => warmReaderCredits(item.chapterId)}
      >
        {/* The verb first, hidden: the row's text names the link, so a reader hears "Resume <title>, <chapter>". */}
        <VisuallyHidden>{started ? <Trans>Resume</Trans> : <Trans>Start</Trans>} </VisuallyHidden>
        <Thumb src={item.coverUrl} size="sm" data-series-cover={item.seriesId} />
        <span className="next-up-copy">
          <span className="next-up-name series-title" data-lines="1">{seriesTitle}</span>
          <span className="next-up-meta">
            <span>{chapterLabel}</span>
            {lastRead && <span>{lastRead}</span>}
          </span>
          <span className="next-up-progress">
            {hasProgress && (
              <span className="next-up-bar" aria-hidden>
                <span style={{ width: `${resumePct}%` }} />
              </span>
            )}
            {unreadChapters > 0 && (
              <span className="next-up-unread">{plural(unreadChapters, { one: '# unread', other: '# unread' })}</span>
            )}
          </span>
        </span>
        <span className="next-up-play" aria-hidden>
          <IconBookFilled size={12} />
        </span>
      </Link>
      <ReadingCardMenu item={item} className="next-up-menu" variant="default" size={26} />
    </div>
  )
})

/** Loading stand-in matching `NextUpList` geometry when Next up sits beside the Continue hero. */
export function NextUpListSkeleton({ rows = 5 }: { rows?: number }) {
  return (
    <div className="next-up" aria-hidden>
      <div className="next-up-head">
        <Skeleton h={14} w={68} />
        <Skeleton h={12} w={20} />
      </div>
      <div className="next-up-list">
        {Array.from({ length: rows }, (_, i) => (
          <div key={i} className="next-up-item">
            <div className="next-up-row">
              <Skeleton w={30} h={45} radius="var(--radius-thumb)" />
              <span className="next-up-copy">
                <Skeleton h={12} w={i % 2 === 0 ? '78%' : '62%'} />
                <Skeleton h={10} w="46%" mt={2} />
                <Skeleton h={3} w="100%" mt={4} radius="xl" />
              </span>
            </div>
          </div>
        ))}
      </div>
    </div>
  )
}
