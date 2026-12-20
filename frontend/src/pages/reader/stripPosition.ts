import { useEffect, useState, useSyncExternalStore } from 'react'

export interface StripPlace { page: number; offset: number; tall: boolean; progress: number }
export interface StripAnchor { page: number; fraction: number; height: number; clipHeight: number }
export interface StripTracker {
  get: () => StripPlace | null; set: (place: StripPlace | null) => void; subscribe: (listener: () => void) => () => void;
  seek: ((progress: number) => void) | null; abandonSeek: (() => void) | null;
  framedTarget: ((from: number, direction: 1 | -1, max: number) => number | undefined) | null;
  anchorAt: ((y: number) => StripAnchor | null) | null; resolveAnchor: ((anchor: StripAnchor) => number | null) | null;
}

export function createStripTracker(): StripTracker {
  let place: StripPlace | null = null
  const listeners = new Set<() => void>()
  return {
    get: () => place,
    set: (next) => {
      if (next === place || (next && place && next.page === place.page && next.offset === place.offset && next.progress === place.progress && next.tall === place.tall)) { return }
      place = next
      for (const listener of listeners) listener()
    },
    subscribe: (listener) => { listeners.add(listener); return () => { listeners.delete(listener) } },
    seek: null,
    abandonSeek: null,
    framedTarget: null,
    anchorAt: null,
    resolveAnchor: null,
  }
}

export function useStripPlace(tracker: StripTracker): StripPlace | null { return useSyncExternalStore(tracker.subscribe, tracker.get, tracker.get) }
const SETTLE_MS = 400

export function useSettledOffset(tracker: StripTracker, enabled: boolean, key: number): { page: number; offset: number } | null {
  const [settled, setSettled] = useState<{ key: number; page: number; offset: number } | null>(null)
  useEffect(() => {
    if (!enabled) return
    let timer: ReturnType<typeof setTimeout> | undefined
    const unsubscribe = tracker.subscribe(() => {
      clearTimeout(timer)
      timer = setTimeout(() => {
        const place = tracker.get()
        if (!place) return
        const offset = place.tall ? Math.round(place.offset * 10_000) / 10_000 : 0
        setSettled((current) => current && current.key === key && current.page === place.page && current.offset === offset ? current : { key, page: place.page, offset })
      }, SETTLE_MS)
    })
    return () => { clearTimeout(timer); unsubscribe() }
  }, [tracker, enabled, key])
  return enabled && settled?.key === key ? settled : null
}

export function liveStripOffset(tracker: StripTracker, page: number, settled: number | undefined): number | undefined {
  if (settled === undefined) return undefined
  const place = tracker.get()
  if (!place || place.page !== page) return settled
  return place.tall ? Math.round(place.offset * 10_000) / 10_000 : 0
}
export interface StripResume { chapterId: number; page: number; offset: number }

export function useStripOffset(
  tracker: StripTracker,
  enabled: boolean,
  chapterId: number,
  page: number,
  resumed: StripResume | null,
): number | undefined {
  const settled = useSettledOffset(tracker, enabled, chapterId)
  if (!enabled) return undefined
  if (settled?.page === page) return settled.offset
  return resumed?.chapterId === chapterId && resumed.page === page ? resumed.offset : 0
}

export function resumeOffsetOf(
  rows: readonly { pageIndex: number; pageOffset?: number }[],
  resumePage: number,
  base: { resumePage: number; resumeOffset?: number },
): number {
  const queued = rows.filter((row) => row.pageIndex === resumePage).at(-1)
  const offset = queued ? (queued.pageOffset ?? 0) : base.resumePage === resumePage ? (base.resumeOffset ?? 0) : 0
  return Number.isFinite(offset) ? Math.min(1, Math.max(0, offset)) : 0
}
