import { useEffect, useRef, useState } from 'react'
import { Button } from '@mantine/core'
import { IconArrowDown, IconArrowUp } from '../../lib/icons'
import { pageBottomEdge, useBottomEdgePx, useBottomEdgeReader } from '../../lib/pageEdges'
import { onPageScroll, pageViewportHeight } from '../../lib/pageScroll'
import type { ChapterPlace } from './nextChapterRow'

type Side = 'above' | 'below'

/**
 * Leads back to the next chapter while the table is on screen and that chapter's row isn't. It
 * reads the rows themselves, because a long table only mounts the ones near the window.
 */
export function NextChapterButton({
  label,
  table,
  head,
  page,
  place,
  onGo,
}: {
  label: string
  table: HTMLElement | null
  /** The pinned toolbar, which covers the rows under it. */
  head: HTMLElement | null
  page: number
  place: ChapterPlace
  onGo: () => void
}) {
  const [side, setSide] = useState<Side | null>(null)
  const { page: rowPage, index } = place
  const button = useRef<HTMLDivElement>(null)
  useBottomEdgeReader(button)
  // Looks again when something at the bottom comes or goes, since that can cover the row.
  const edge = useBottomEdgePx()

  useEffect(() => {
    if (!table) return
    const find = (): Side | null => {
      const box = table.getBoundingClientRect()
      const top = head?.getBoundingClientRect().bottom ?? 0
      const bottom = pageViewportHeight() - (button.current ? pageBottomEdge(button.current) : 0)
      // A strip of the table at either end of the window is not enough to offer it.
      if (box.bottom < top + 96 || box.top > bottom - 96) return null
      if (rowPage !== page) return rowPage < page ? 'above' : 'below'
      const row = table.querySelector<HTMLElement>(`tr[data-row-idx="${index}"]`)
      if (!row) {
        const first = table.querySelector<HTMLElement>('tr[data-row-idx]:not(.chapter-volume-row)')
        return first && Number(first.dataset.rowIdx) > index ? 'above' : 'below'
      }
      const { top: rowTop, bottom: rowBottom } = row.getBoundingClientRect()
      if (rowBottom <= top || row.hasAttribute('data-covered')) return 'above'
      return rowTop >= bottom ? 'below' : null
    }
    let frame = 0
    const schedule = () => {
      frame ||= requestAnimationFrame(() => {
        frame = 0
        setSide(find())
      })
    }
    schedule()
    const unlisten = onPageScroll(schedule)
    window.addEventListener('resize', schedule, { passive: true })
    const observer = new ResizeObserver(schedule)
    observer.observe(table)
    return () => {
      unlisten()
      window.removeEventListener('resize', schedule)
      observer.disconnect()
      cancelAnimationFrame(frame)
    }
  }, [table, head, page, rowPage, index, edge])

  // Kept while it fades out, so the arrow doesn't turn on the way.
  const [shownSide, setShownSide] = useState<Side>('below')
  if (side && side !== shownSide) setShownSide(side)

  return (
    <div ref={button} className="chapter-next-go above-bottom-edge" data-shown={side ? '' : undefined} inert={!side}>
      <Button
        size="xs"
        variant="default"
        leftSection={shownSide === 'above' ? <IconArrowUp size={16} /> : <IconArrowDown size={16} />}
        onClick={onGo}
      >
        {label}
      </Button>
    </div>
  )
}
