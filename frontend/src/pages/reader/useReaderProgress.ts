import { useCallback, useEffect, useRef } from 'react'
import { ApiError } from '../../api/client'
import { flushProgress, saveProgress } from '../../api/reader'
import { noteReaderExit } from '../../lib/readerExit'
import { notifications } from '../../lib/toast'
import type { ReadingClock } from './useReadingClock'

const DEBOUNCE_MS = 1500

/**
 * A move within the page last written (a tall continuous slice) waits this long instead: each pause
 * in scrolling settles a new offset, and the hide, unmount and chapter-change flushes send the live
 * one anyway, so resuming stays exact.
 */
const OFFSET_DEBOUNCE_MS = 12_000

let debounceMs = DEBOUNCE_MS
let offsetDebounceMs = OFFSET_DEBOUNCE_MS

export function setProgressDebounceForTest(ms: number | null, offsetMs?: number | null) {
  debounceMs = ms ?? DEBOUNCE_MS
  offsetDebounceMs = offsetMs ?? OFFSET_DEBOUNCE_MS
}

/** How long a final flush waits for the save in flight before sending anyway. */
const FLUSH_CHAIN_WAIT_MS = 2000

/**
 * How often banked reading time is reported when nothing else is writing. Page turns carry it
 * along for free, so this only fires on a chapter being read without them: a long continuous
 * strip, or a page somebody is staring at.
 */
const HEARTBEAT_MS = 60_000

/**
 * A write the server refused (4xx) would be refused again; anything else (offline, a restart, a 5xx)
 * is worth sending again. Positions are absolute, so a resend is safe.
 */
export function worthResending(error: unknown) {
  return !(error instanceof ApiError && error.status < 500)
}

/**
 * Somebody marked the chapters of this file again while it was open, so no position from this page list
 * is taken any more. The one failure that is told: reading on would lose everything after it.
 */
export function tellStartsMoved(error: unknown) {
  if (!(error instanceof ApiError) || error.code !== 'error.reader.startsMoved') return
  notifications.show({ id: 'reader-starts-moved', color: 'var(--warn)', message: error.message, autoClose: false })
}

/** Offsets closer than this are the same place: a resumed strip lands within a pixel or two of the saved one. */
const OFFSET_EPSILON = 0.005

/**
 * Reports the reader's position and its reading time, debounced, and flushes on tab hide /
 * unmount so closing the browser mid-chapter still resumes in the right place. Positions are
 * absolute page indices; time is a delta of seconds since the last report, consumed from the
 * clock only when a request is actually being sent, so a swallowed failure loses it and nothing
 * double-counts it. Failures stay silent: losing a position must never interrupt reading.
 *
 * `complete` rides along on every write once set, so a completion never depends on the server
 * deriving it from the page index. `false` is sent too, to stop the server deriving one; leave it
 * undefined to let it. The returned `handOver` is for a caller that writes a chapter being left itself: it
 * drops the pending write and puts the caller's after the ones on their way and before any later one. So
 * two completing writes never race, and a slow write cannot land after a newer one of a chapter gone back to.
 *
 * `offset` is how far down `page` the continuous strip is (0 to 1), sent with the position. Leave it
 * undefined where it has no meaning (the paged layouts), which the server stores as the page's top.
 * `liveOffset` gives the unsettled one for the final flush, which cannot wait for scrolling to stop.
 *
 * `holdOpening` is for a chapter opened at a page it was sent to rather than its saved place (a Last
 * pages tile): the opening position is never written, not even by the heartbeat or the final flush
 * carrying banked time, so looking at an earlier page never moves Continue reading back. The first
 * move away writes as usual. `holding()` tells a caller writing on its own whether that is now.
 *
 * `marks` is the manifest's, sent with every position.
 */
export function useReaderProgress(
  chapterId: number | undefined,
  seriesId: number | undefined,
  page: number,
  pageCount: number,
  complete: boolean | undefined,
  enabled: boolean,
  clock: ReadingClock,
  onFlushed?: () => void,
  offset?: number,
  liveOffset?: () => number | undefined,
  holdOpening = false,
  marks?: string,
) {
  const latest = useRef({ chapterId, seriesId, page, pageCount, complete, offset, marks })
  const pending = useRef(false)
  const timer = useRef<ReturnType<typeof setTimeout> | undefined>(undefined)
  const inflight = useRef<Promise<void>>(Promise.resolve())
  // Where the chapter was opened, and whether anything has been written since. Opening is not a
  // reason to write: the position on record already is this one.
  const opened = useRef<{ chapterId: number; page: number; offset: number; written: boolean } | undefined>(undefined)
  // The page and completion of the last write, or of the opening before any.
  const recorded = useRef<{ chapterId: number; page: number; complete: boolean | undefined } | undefined>(undefined)

  // Held in a ref so a caller passing an inline arrow does not restart the debounce and the
  // heartbeat on every render, which would mean the timers never actually fire.
  const flushedHandler = useRef(onFlushed)
  flushedHandler.current = onFlushed
  // The flush on hide or unmount reads the strip as it is now; `offset` only moves once scrolling settles.
  const liveOffsetRef = useRef(liveOffset)
  liveOffsetRef.current = liveOffset

  latest.current = { chapterId, seriesId, page, pageCount, complete, offset, marks }
  const holdRef = useRef(holdOpening)
  holdRef.current = holdOpening

  if (!enabled || !chapterId) {
    opened.current = undefined
  } else if (opened.current?.chapterId !== chapterId) {
    opened.current = { chapterId, page, offset: offset ?? 0, written: false }
    recorded.current = { chapterId, page, complete }
  }

  // Chained onto the previous send rather than tracked standalone: heartbeat and debounce saves
  // overlap, and tracking only the last one let an older, slower request land after a newer save
  // or after the final flush and regress the persisted position. Chaining serializes them, so
  // whatever `handOver` puts behind `inflight.current` waits for every send still queued, in order.
  /** The reader is still where it was sent to and nothing has been written: the opening is held. */
  const holding = useCallback(() => {
    const start = opened.current
    const now = latest.current
    return (
      holdRef.current &&
      start !== undefined &&
      !start.written &&
      start.chapterId === now.chapterId &&
      start.page === now.page &&
      !now.complete
    )
  }, [])

  const send = useCallback(
    (id: number, series: number, at: number, done: boolean | undefined, within: number | undefined) => {
      // Seconds are pulled from the clock now, at the moment this send is decided, not once its
      // turn in the chain comes up: waiting would let time banked while queued behind an earlier
      // request bleed into this send instead of a later one.
      const seconds = clock.take()
      const { pageCount: count, marks: cut } = latest.current
      if (opened.current?.chapterId === id) opened.current.written = true
      const record = { chapterId: id, page: at, complete: done }
      recorded.current = record
      inflight.current = inflight.current
        .then(() => saveProgress(id, series, at, done, seconds, count, within, cut))
        .catch((error: unknown) => {
          tellStartsMoved(error)
          // The next write or flush sends the position again; the seconds taken stay lost.
          if (worthResending(error) && recorded.current === record) pending.current = true
        })
    },
    [clock],
  )

  useEffect(() => {
    if (!enabled || !chapterId || seriesId === undefined) return

    const start = opened.current
    const unmoved = start && !start.written && start.page === page && Math.abs(start.offset - (offset ?? 0)) < OFFSET_EPSILON
    if ((unmoved && !complete) || holding()) {
      pending.current = false
      return
    }

    const last = recorded.current
    const sameSpot = last?.chapterId === chapterId && last.page === page && last.complete === complete
    pending.current = true
    timer.current = setTimeout(() => {
      if (!pending.current) return
      pending.current = false
      send(chapterId, seriesId, page, complete, latest.current.offset)
    }, sameSpot ? offsetDebounceMs : debounceMs)

    return () => clearTimeout(timer.current)
  }, [chapterId, seriesId, page, complete, offset, enabled, send, holding])

  useEffect(() => {
    if (!enabled) return

    const beat = setInterval(() => {
      const { chapterId: id, seriesId: series, page: at, complete: done, offset: within } = latest.current
      // A failed write is sent again here too, so a reader who stays on one page does not keep it waiting.
      if (!id || series === undefined || (!pending.current && clock.pending() === 0) || holding()) return
      clearTimeout(timer.current)
      pending.current = false
      send(id, series, at, done, within)
    }, HEARTBEAT_MS)

    return () => clearInterval(beat)
  }, [enabled, clock, send, holding])

  useEffect(() => {
    if (!enabled) return

    const flush = (direct: boolean) => {
      const { chapterId: id, seriesId: series, page: at, pageCount: count, complete: done, offset: settled, marks: cut } = latest.current
      const within = liveOffsetRef.current?.() ?? settled
      // Banked seconds are worth a write on their own: this is the last chance to report the
      // stretch since the previous one, and a hidden tab may never come back.
      if (!id || series === undefined || holding()) return
      // The flush carries the latest position, so a debounce still armed would only repeat it.
      clearTimeout(timer.current)
      const run = () => {
        // Checked when it runs: on unmount that is after the save in flight, which may have failed.
        if (!pending.current && clock.pending() === 0) {
          // A save before this one wrote it all, but only this flush says that the pages may ask again.
          if (!direct && opened.current?.written) flushedHandler.current?.()
          return
        }
        pending.current = false
        const seconds = clock.take()
        if (opened.current?.chapterId === id) opened.current.written = true
        const record = { chapterId: id, page: at, complete: done }
        recorded.current = record
        return flushProgress(id, series, at, done, seconds, count, within, cut)
          .then(() => {
            // Only now has the write committed, so a refetch started any earlier could read the old state.
            flushedHandler.current?.()
          })
          .catch((error: unknown) => {
            tellStartsMoved(error)
            if (worthResending(error) && recorded.current === record) pending.current = true
          })
      }
      // A hidden or closing page may be frozen before anything queued runs, so those send at once
      // (keepalive). Only the unmount flush goes after the save already in flight, so that one
      // cannot land later and put the older position back; a hung save is only waited on briefly.
      if (direct) {
        void run()
        return
      }
      inflight.current = Promise.race([
        inflight.current,
        new Promise<void>((resolve) => setTimeout(resolve, FLUSH_CHAIN_WAIT_MS)),
      ]).then(run)
    }

    const onVisibility = () => {
      if (document.visibilityState === 'hidden') flush(true)
    }

    document.addEventListener('visibilitychange', onVisibility)
    const onPageHide = () => flush(true)
    window.addEventListener('pagehide', onPageHide)
    return () => {
      document.removeEventListener('visibilitychange', onVisibility)
      window.removeEventListener('pagehide', onPageHide)
      flush(false)
      noteReaderExit(inflight.current)
    }
  }, [enabled, clock, holding])

  const handOver = useCallback((write: () => Promise<void>): Promise<void> => {
    clearTimeout(timer.current)
    pending.current = false
    const written = inflight.current.then(write)
    inflight.current = written.catch(() => {})
    return written
  }, [])

  /** Takes the next position as where the chapter opened: the reader moved there itself, before anything was written. */
  const rebase = useCallback(() => {
    if (opened.current && !opened.current.written) {
      opened.current = undefined
      recorded.current = undefined
    }
  }, [])

  return { handOver, rebase, holding }
}
