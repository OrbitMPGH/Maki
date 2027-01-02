import { memo, useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type CSSProperties, type RefObject } from 'react'
import { flushSync } from 'react-dom'
import { plural } from '@lingui/core/macro'
import { useLingui } from '@lingui/react/macro'
import type { ChapterProgressDto } from '../../api/reader'
import type { ChapterDto } from '../../api/types'
import { chapterRangeLabel, formatDecimal } from '../../format'
import { onPageScroll, pageViewportHeight } from '../../lib/pageScroll'
import type { RenderedRow } from './ChapterTableBody'
import {
  bucketEnds,
  bucketOf,
  numberAt,
  numbersOn,
  type RangeBucket,
  rangeBuckets,
  rangeMarks,
  rangeRows,
  type RangeScale,
  shareOf,
  stopFor,
} from './chapterRange'
import type { ChapterRowPlaces } from './useChapterTableWindow'

const MARKS_WIDE = 14
const MARKS_PHONE = 5
const LONG_STEP = 10
/** How long the list may take to arrive where a key sent it. */
const ARRIVE_MS = 500

/** What the bar takes up while its chapters are on the way, so the table doesn't move when they land. */
export function ChapterRangePlaceholder() {
  return (
    <div className="chapter-range" data-empty aria-hidden>
      <div className="chapter-range-track" />
      <div className="chapter-range-marks" />
    </div>
  )
}

const Buckets = memo(function Buckets({ buckets, reversed }: { buckets: RangeBucket[]; reversed: boolean }) {
  const drawn = buckets.map((bucket, i) => (
    <i
      key={i}
      data-none={bucket.total === 0 || undefined}
      style={
        {
          '--range-read': `${bucket.fill[0]}%`,
          '--range-watched': `${bucket.fill[1]}%`,
          '--range-disk': `${bucket.fill[2]}%`,
          '--range-missing': `${bucket.fill[3]}%`,
        } as CSSProperties
      }
    />
  ))
  return reversed ? drawn.reverse() : drawn
})

/**
 * The whole series as one bar over its list: equal buckets of chapter numbers with what is read and on
 * disk in each, and a frame around what is on screen. Pressing or dragging goes there. It holds what
 * the list holds, so a filter empties the buckets it leaves nothing in, and it runs the way the list does.
 */
export const ChapterRangeBar = memo(function ChapterRangeBar({
  scale,
  chapters,
  progress,
  rows,
  descending,
  phone,
  places,
  tbody,
  listTop,
  onGo,
}: {
  scale: RangeScale
  /** What the list holds, folded volumes included. */
  chapters: readonly ChapterDto[]
  progress: ReadonlyMap<number, ChapterProgressDto>
  rows: readonly RenderedRow[]
  descending: boolean
  phone: boolean
  places: RefObject<ChapterRowPlaces>
  tbody: HTMLElement | null
  /** Where the rows begin to show under what is pinned over them, from the window's top. */
  listTop: () => number
  /** Brings a row to the top of the list. */
  onGo: (row: number) => void
}) {
  const { t } = useLingui()
  const track = useRef<HTMLDivElement>(null)
  const frame = useRef<HTMLDivElement>(null)
  const buckets = useMemo(() => rangeBuckets(scale, chapters, progress), [scale, chapters, progress])
  const held = useMemo(() => rangeRows(rows), [rows])
  const marks = useMemo(() => rangeMarks(scale, phone ? MARKS_PHONE : MARKS_WIDE), [scale, phone])
  /** The bucket at the top of the screen, which is the slider's value. A list that got shorter may no longer have it. */
  const [topBucket, setAt] = useState(0)
  const at = Math.min(topBucket, scale.count - 1)
  /** What the tip is about: where the pointer is, or the bucket a key went to. */
  const [aim, setAim] = useState<{ number: number; x: number; by: 'mouse' | 'touch' | 'key' } | null>(null)
  const [dragging, setDragging] = useState(false)
  /** Where the bar is, read when a pointer or a key comes to it: reading it on each move would lay the page out again. */
  const span = useRef({ left: 0, width: 0 })
  const readSpan = () => {
    const box = track.current?.getBoundingClientRect()
    if (box) span.current = { left: box.left, width: box.width }
  }
  /** The bucket a key went to. It stays the value while it is on screen, though the page may end before it is on top. */
  const keyed = useRef<{ bucket: number; until: number } | null>(null)

  const alongList = useCallback((share: number) => (descending ? 1 - share : share), [descending])

  useLayoutEffect(() => {
    if (!tbody) return
    const draw = () => {
      const el = frame.current
      if (!el) return
      const top = tbody.getBoundingClientRect().top
      const from = Math.max(0, listTop() - top + 1)
      const to = pageViewportHeight() - top
      const seen = to > 0 ? numbersOn(held, places.current.indexAt(from), places.current.indexAt(to)) : null
      el.toggleAttribute('data-off', seen === null)
      if (!seen) return
      const low = alongList(shareOf(scale, seen[0]))
      const high = alongList(shareOf(scale, seen[1] + 1))
      // Its least width is 10px (series.css), which must not stand out over the end.
      el.style.insetInlineStart = `min(${Math.min(low, high) * 100}%, calc(100% - 10px))`
      el.style.width = `${Math.abs(high - low) * 100}%`
      const [first, last] = [bucketOf(scale, seen[0]), bucketOf(scale, seen[1])]
      const { bucket, until } = keyed.current ?? { bucket: -1, until: 0 }
      if ((bucket < first || bucket > last) && performance.now() > until) keyed.current = null
      setAt(keyed.current?.bucket ?? (descending ? last : first))
    }
    let waiting = 0
    const schedule = () => {
      waiting ||= requestAnimationFrame(() => {
        waiting = 0
        draw()
      })
    }
    schedule()
    const unlisten = onPageScroll(schedule)
    const observer = new ResizeObserver(schedule)
    observer.observe(tbody)
    window.addEventListener('resize', schedule, { passive: true })
    return () => {
      unlisten()
      observer.disconnect()
      window.removeEventListener('resize', schedule)
      cancelAnimationFrame(waiting)
    }
  }, [tbody, listTop, held, scale, descending, alongList, places])

  // iOS takes a finger near the window's edge for its way back, whatever touch-action says.
  useEffect(() => {
    const el = track.current
    const stay = (event: TouchEvent) => event.preventDefault()
    el?.addEventListener('touchstart', stay, { passive: false })
    return () => el?.removeEventListener('touchstart', stay)
  }, [])

  // One jump a frame at most, and after a slow one as much time again for the number to follow the thumb.
  const wanted = useRef<number | null>(null)
  const jump = useRef(0)
  const freeAt = useRef(0)
  const goTo = (number: number) => {
    const stop = stopFor(held, number)
    if (!stop) return
    wanted.current = stop.row
    const go = () => {
      const from = performance.now()
      if (from < freeAt.current) {
        jump.current = requestAnimationFrame(go)
        return
      }
      jump.current = 0
      const row = wanted.current
      wanted.current = null
      if (row === null) return
      flushSync(() => onGo(row))
      const now = performance.now()
      freeAt.current = now + (now - from)
    }
    jump.current ||= requestAnimationFrame(go)
  }
  useEffect(() => () => cancelAnimationFrame(jump.current), [])

  const aimAt = (clientX: number, by: 'mouse' | 'touch') => {
    const { left, width } = span.current
    const x = Math.min(width, Math.max(0, clientX - left))
    const share = width === 0 ? 0 : x / width
    const number = numberAt(scale, alongList(document.documentElement.dir === 'rtl' ? 1 - share : share))
    setAim({ number, x, by })
    return number
  }

  const onKeyDown = (event: React.KeyboardEvent) => {
    const forward = document.documentElement.dir === 'rtl' ? 'ArrowLeft' : 'ArrowRight'
    const back = forward === 'ArrowLeft' ? 'ArrowRight' : 'ArrowLeft'
    const steps: Record<string, number> = { [forward]: 1, [back]: -1, ArrowDown: 1, ArrowUp: -1, PageDown: LONG_STEP, PageUp: -LONG_STEP, Home: -Infinity, End: Infinity }
    const step = steps[event.key]
    if (step === undefined || event.altKey || event.ctrlKey || event.metaKey) return
    event.preventDefault()
    // Keys go down the list, whichever way its numbers run, past buckets the filter has emptied.
    const way = Math.sign(step) * (descending ? -1 : 1)
    let bucket = Math.min(scale.count - 1, Math.max(0, at + step * (descending ? -1 : 1)))
    const turn = Math.abs(step) === Infinity ? -way : way
    while (buckets[bucket]?.total === 0) bucket += turn
    if (!buckets[bucket]) return
    const [from, to] = bucketEnds(scale, bucket)
    keyed.current = { bucket, until: performance.now() + ARRIVE_MS }
    setAt(bucket)
    readSpan()
    const share = alongList((bucket + 0.5) / scale.count)
    setAim({ number: from, x: span.current.width * (document.documentElement.dir === 'rtl' ? 1 - share : share), by: 'key' })
    goTo(descending ? to : from)
  }

  const describe = (bucket: number) => {
    const [from, to] = bucketEnds(scale, bucket)
    const { read, onDisk, missing } = buckets[bucket]
    const counts = [
      read > 0 && t`${read} read`,
      onDisk > 0 && t`${onDisk} on disk`,
      missing > 0 && plural(missing, { one: '# file missing', other: '# files missing' }),
    ].filter((part) => part !== false)
    return { range: chapterRangeLabel(from, to), counts: counts.length > 0 ? counts.join(', ') : t`none on disk` }
  }
  const { range: atRange, counts: atCounts } = describe(at)
  const aimed = aim && (dragging || aim.by !== 'touch') ? describe(bucketOf(scale, aim.number)) : null
  const aimedNumber = aim ? formatDecimal(stopFor(held, aim.number)?.number ?? aim.number) : ''

  return (
    <div className="chapter-range" data-dragging={dragging || undefined}>
      <div
        ref={track}
        className="chapter-range-track"
        role="slider"
        tabIndex={0}
        aria-label={t`Chapters`}
        aria-orientation="horizontal"
        aria-valuemin={1}
        aria-valuemax={scale.count}
        aria-valuenow={descending ? scale.count - at : at + 1}
        aria-valuetext={`${atRange}, ${atCounts}`}
        onKeyDown={onKeyDown}
        onBlur={() => setAim((now) => (now?.by === 'key' ? null : now))}
        onPointerDown={(event) => {
          if (event.button !== 0) return
          event.currentTarget.setPointerCapture(event.pointerId)
          keyed.current = null
          readSpan()
          setDragging(true)
          goTo(aimAt(event.clientX, event.pointerType === 'mouse' ? 'mouse' : 'touch'))
        }}
        onPointerEnter={readSpan}
        onPointerMove={(event) => {
          if (!dragging && event.pointerType !== 'mouse') return
          const number = aimAt(event.clientX, event.pointerType === 'mouse' ? 'mouse' : 'touch')
          if (dragging) goTo(number)
        }}
        onLostPointerCapture={() => {
          setDragging(false)
          setAim((now) => (now?.by === 'touch' ? null : now))
        }}
        onPointerLeave={() => {
          if (!dragging) setAim(null)
        }}
      >
        <Buckets buckets={buckets} reversed={descending} />
        <div ref={frame} className="chapter-range-frame" data-off="" aria-hidden />
        {aimed && (
          <div
            className="chapter-range-tip mv-fade"
            data-thumb={aim?.by === 'touch' || undefined}
            // Centred on the pointer, and never out over either end.
            style={{ left: aim?.x, translate: `min(max(-50%, ${-(aim?.x ?? 0)}px), calc(${span.current.width - (aim?.x ?? 0)}px - 100%))` }}
            aria-hidden
          >
            {aim?.by === 'touch' ? (
              chapterRangeLabel(aimedNumber, aimedNumber)
            ) : (
              <>
                <b>{aimed.range}</b> {aimed.counts}
              </>
            )}
          </div>
        )}
      </div>
      <div className="chapter-range-marks" aria-hidden>
        {marks.map((mark) => (
          <span
            key={mark.number}
            data-edge={alongList(mark.share) < 0.02 ? 'start' : alongList(mark.share) > 0.97 ? 'end' : undefined}
            style={{ insetInlineStart: `${alongList(mark.share) * 100}%` }}
          >
            {mark.number}
          </span>
        ))}
      </div>
    </div>
  )
})
