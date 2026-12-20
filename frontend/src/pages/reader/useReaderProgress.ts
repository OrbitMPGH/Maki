import { useCallback, useEffect, useRef } from 'react'
import { ApiError } from '../../api/client'
import { flushProgress, saveProgress } from '../../api/reader'
import type { ReadingClock } from './useReadingClock'

const DEBOUNCE_MS = 1500
const OFFSET_DEBOUNCE_MS = 12_000
let debounceMs = DEBOUNCE_MS
let offsetDebounceMs = OFFSET_DEBOUNCE_MS

export function setProgressDebounceForTest(ms: number | null, offsetMs?: number | null) { debounceMs = ms ?? DEBOUNCE_MS; offsetDebounceMs = offsetMs ?? OFFSET_DEBOUNCE_MS }
const FLUSH_CHAIN_WAIT_MS = 2000
const HEARTBEAT_MS = 60_000

export function worthResending(error: unknown) { return !(error instanceof ApiError && error.status < 500) }
const OFFSET_EPSILON = 0.005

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
) {
  const latest = useRef({ chapterId, seriesId, page, pageCount, complete, offset })
  const pending = useRef(false)
  const timer = useRef<ReturnType<typeof setTimeout> | undefined>(undefined)
  const inflight = useRef<Promise<void>>(Promise.resolve())
  const opened = useRef<{ chapterId: number; page: number; offset: number; written: boolean } | undefined>(undefined)
  const recorded = useRef<{ chapterId: number; page: number; complete: boolean | undefined } | undefined>(undefined)
  const flushedHandler = useRef(onFlushed)
  flushedHandler.current = onFlushed
  const liveOffsetRef = useRef(liveOffset)
  liveOffsetRef.current = liveOffset
  latest.current = { chapterId, seriesId, page, pageCount, complete, offset }
  const holdRef = useRef(holdOpening)
  holdRef.current = holdOpening
  if (!enabled || !chapterId) { opened.current = undefined } else if (opened.current?.chapterId !== chapterId) {
    opened.current = { chapterId, page, offset: offset ?? 0, written: false }
    recorded.current = { chapterId, page, complete }
  }
  const holding = useCallback(() => {
    const start = opened.current
    const now = latest.current
    return holdRef.current && start !== undefined && !start.written && start.chapterId === now.chapterId && start.page === now.page && !now.complete
  }, [])
  const send = useCallback(
    (id: number, series: number, at: number, done: boolean | undefined, within: number | undefined) => {
      const seconds = clock.take()
      const count = latest.current.pageCount
      if (opened.current?.chapterId === id) opened.current.written = true
      const record = { chapterId: id, page: at, complete: done }
      recorded.current = record
      inflight.current = inflight.current .then(() => saveProgress(id, series, at, done, seconds, count, within))
        .catch((error: unknown) => { if (worthResending(error) && recorded.current === record) pending.current = true })
    },
    [clock],
  )
  useEffect(() => {
    if (!enabled || !chapterId || seriesId === undefined) return
    const start = opened.current
    const unmoved = start && !start.written && start.page === page && Math.abs(start.offset - (offset ?? 0)) < OFFSET_EPSILON
    if ((unmoved && !complete) || holding()) { pending.current = false; return }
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
      const { chapterId: id, seriesId: series, page: at, pageCount: count, complete: done, offset: settled } = latest.current
      const within = liveOffsetRef.current?.() ?? settled
      if (!id || series === undefined || holding()) return
      clearTimeout(timer.current)
      const run = () => {
        if (!pending.current && clock.pending() === 0) return
        pending.current = false
        const seconds = clock.take()
        if (opened.current?.chapterId === id) opened.current.written = true
        const record = { chapterId: id, page: at, complete: done }
        recorded.current = record
        return flushProgress(id, series, at, done, seconds, count, within) .then(() => { flushedHandler.current?.() })
          .catch((error: unknown) => { if (worthResending(error) && recorded.current === record) pending.current = true })
      }
      if (direct) { void run(); return }
      inflight.current = Promise.race([inflight.current, new Promise<void>((resolve) => setTimeout(resolve, FLUSH_CHAIN_WAIT_MS))]).then(run)
    }
    const onVisibility = () => { if (document.visibilityState === 'hidden') flush(true) }
    document.addEventListener('visibilitychange', onVisibility)
    const onPageHide = () => flush(true)
    window.addEventListener('pagehide', onPageHide)
    return () => { document.removeEventListener('visibilitychange', onVisibility); window.removeEventListener('pagehide', onPageHide); flush(false) }
  }, [enabled, clock, holding])
  const settle = useCallback(() => { clearTimeout(timer.current); pending.current = false; return inflight.current }, [])
  const rebase = useCallback(() => {
    if (opened.current && !opened.current.written) { opened.current = undefined; recorded.current = undefined }
  }, [])
  return { settle, rebase, holding }
}
