import { memo, useCallback, useLayoutEffect, useRef, useState, type ReactNode } from 'react'
import { Skeleton, VisuallyHidden } from '@mantine/core'
import { IconBookFilled } from '../../lib/icons'
import { Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import type { HomeReadingItem } from '../../api/hooks'
import { warmReaderCredits } from '../../api/reader'
import { relativeTime } from '../ui/time'
import { SeriesLine } from '../ui/SeriesLine'
import { ReadingCardMenu } from './ReadingCardMenu'
import { serverChapterLabel } from '../../format'
import { ProgressBar } from '../ui/ProgressBar'
import { Reflow } from '../ui/Reflow'

/**
 * Next up as a list of rows in a card beside the Continue hero: thumb, title, chapter and recency,
 * and a progress bar with the unread count. The list scrolls inside the card once it runs out of
 * hero, with a fade at whichever end has more. Each row opens its chapter in the reader, like
 * every other reading card.
 */
export function NextUpList({
  items,
  filters,
  action,
  foot,
}: {
  items: HomeReadingItem[]
  /** On a line of their own under the heading. They hold the counts, so the heading's own goes. */
  filters?: ReactNode
  /** At the far end of the heading. */
  action?: ReactNode
  /** Under the list, outside its scroll. */
  foot?: ReactNode
}) {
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
        {!filters && <span className="next-up-count">{items.length}</span>}
        {action}
      </div>
      {filters}
      <div
        ref={listRef}
        className="next-up-list"
        data-fade-start={reach.up || undefined}
        data-fade-end={reach.down || undefined}
      >
        <Reflow within={listRef} kind="row">
          {items.map((item) => (
            <NextUpRow key={item.chapterId} item={item} />
          ))}
        </Reflow>
      </div>
      {foot}
    </section>
  )
}

const NextUpRow = memo(function NextUpRow({ item }: { item: HomeReadingItem }) {
  const hasProgress = item.pageCount > 0
  const started = item.page > 0
  const lastRead = relativeTime(item.lastReadAt, 'narrow')
  const { seriesTitle, unreadChapters, pageCount } = item
  const pageNumber = item.page + 1
  const chapterLabel = serverChapterLabel(item.chapterLabel)
  return (
    <SeriesLine
      className="next-up-item"
      data-reflow={`series:${item.seriesId}`}
      seriesId={item.seriesId}
      to={`/read/${item.chapterId}`}
      onPointerEnter={() => warmReaderCredits(item.chapterId)}
      onFocus={() => warmReaderCredits(item.chapterId)}
      // The verb first, hidden: the title names the link, so a reader hears "Resume <title>".
      title={
        <>
          <VisuallyHidden>{started ? <Trans>Resume</Trans> : <Trans>Start</Trans>} </VisuallyHidden>
          {seriesTitle}
        </>
      }
      titleLines={1}
      coverUrl={item.coverUrl}
      meta={[chapterLabel, lastRead]}
      keep={
        unreadChapters > 0 && (
          <span className="next-up-unread">{plural(unreadChapters, { one: '# unread', other: '# unread' })}</span>
        )
      }
      bar={
        hasProgress && (
          <ProgressBar
            kind="read"
            value={started ? pageNumber : 0}
            max={pageCount}
            size={3}
            className="next-up-bar"
          />
        )
      }
      end={
        <>
          <span className="next-up-play" aria-hidden>
            <IconBookFilled size={12} />
          </span>
          <ReadingCardMenu item={item} className="next-up-menu" variant="default" size={26} />
        </>
      }
    />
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
          <div key={i} className="series-line next-up-item">
            <Skeleton w={32} h={48} radius="var(--radius-control)" style={{ flexShrink: 0 }} />
            <span className="series-line-text">
              <Skeleton h={12} w={i % 2 === 0 ? '78%' : '62%'} />
              <Skeleton h={10} w="46%" mt={6} />
              <Skeleton h={3} w="100%" mt={6} radius="xl" />
            </span>
          </div>
        ))}
      </div>
    </div>
  )
}
