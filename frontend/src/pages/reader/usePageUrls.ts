import { useEffect, useMemo, useRef, useState } from 'react'
import { api, apiRootNow, getInitialize } from '../../api/client'
import {
  pageUrl,
  pageUrlNow,
  type ReaderManifest,
} from '../../api/reader'
import { avifSupport, avifSupportNow } from '../../lib/avifSupport'
import { openingPage } from '../../lib/warmChapter'
import { holdPage, retainHeldPages } from './pageBlobs'

const EMPTY_URLS: string[] = []

/**
 * Resolves every page's URL once per chapter. Computed synchronously via `useMemo` whenever
 * `apiRootNow()` and the AVIF probe have answered (the normal case after boot), avoiding an extra mount tick.
 * Pass `enabled = false` to defer URL array allocation (e.g. thumbnails while chrome is hidden).
 */
export function usePageUrls(
  chapterId: number,
  pageCount: number,
  version: string | undefined,
  thumb = false,
  enabled = true,
) {
  const [ready, setReady] = useState(() => apiRootNow() !== null && (thumb || avifSupportNow() !== null))
  const [attempt, setAttempt] = useState(0)

  useEffect(() => {
    if (ready || !enabled || !pageCount) return
    let cancelled = false
    let retryTimer: ReturnType<typeof setTimeout> | undefined
    void Promise.all([getInitialize(), thumb ? null : avifSupport()]).then(
      () => {
        if (!cancelled) setReady(true)
      },
      () => {
        if (cancelled) return
        retryTimer = setTimeout(() => {
          if (!cancelled) setAttempt((n) => n + 1)
        }, 1500)
      },
    )
    return () => {
      cancelled = true
      if (retryTimer !== undefined) clearTimeout(retryTimer)
    }
  }, [ready, enabled, pageCount, thumb, attempt])

  return useMemo(() => {
    if (!enabled || !pageCount || !ready) return EMPTY_URLS
    const urls: string[] = new Array(pageCount)
    for (let i = 0; i < pageCount; i++) {
      const url = pageUrlNow(chapterId, i, thumb, version)
      if (url === null) return EMPTY_URLS
      urls[i] = url
    }
    return urls
  }, [chapterId, pageCount, version, thumb, enabled, ready])
}

/** The page itself and the `count` after it, for a reader that turns one page at a time. */
export function pagesFrom(page: number, count: number): number[] {
  return count <= 0 ? [] : Array.from({ length: count + 1 }, (_, i) => page + i)
}

// The pages ahead are often decoded before the one on screen has been drawn, and the browser counts
// as idle in between. Long enough for that page to be up first.
const SETTLE_MS = 250

function whenIdle(run: () => void) {
  setTimeout(() => {
    // Safari has no requestIdleCallback.
    if (typeof requestIdleCallback === 'function') requestIdleCallback(run)
    else run()
  }, SETTLE_MS)
}

/**
 * Holds the given pages in memory (`pageBlobs.ts`) and decodes them ahead of the turn. A page that
 * leaves the window stays held until the memory cap pushes it out, so turning back is as quick as
 * turning forward. `onMeasure` receives each page's size as it loads, which is how double-page
 * pairing learns about wide pages before they are reached. `onIdle` receives each decoded page once
 * the browser has nothing better to do, one page at a time: work a turn would otherwise wait for.
 */
export function usePreload(
  urls: string[],
  pages: number[],
  onMeasure?: (index: number, image: HTMLImageElement) => void,
  onIdle?: (index: number, image: HTMLImageElement) => void,
) {
  const decoded = useRef(new Map<string, HTMLImageElement>())
  const measure = useRef(onMeasure)
  measure.current = onMeasure
  const idle = useRef(onIdle)
  idle.current = onIdle

  useEffect(() => retainHeldPages(), [])

  useEffect(() => {
    const images = decoded.current
    return () => {
      for (const image of images.values()) {
        image.onload = null
        image.src = ''
      }
      images.clear()
    }
  }, [urls])

  useEffect(() => {
    const images = decoded.current
    const wanted = new Set<string>()
    for (const index of pages) {
      const src = urls[index]
      if (!src) continue
      wanted.add(src)
      if (images.has(src)) continue
      const image = new Image()
      images.set(src, image)
      void holdPage(src).then((held) => {
        if (images.get(src) !== image) return
        image.onload = () => measure.current?.(index, image)
        image.src = held ?? src
        void image.decode().then(
          () => whenIdle(() => {
            if (images.get(src) === image) idle.current?.(index, image)
          }),
          () => {},
        )
      })
    }
    for (const [src, image] of images) {
      if (wanted.has(src)) continue
      image.onload = null
      image.src = ''
      images.delete(src)
    }
  }, [urls, pages])
}

/**
 * Fetches `count` pages of another chapter, from the one it opens at, so a turn into it lands on loaded
 * images. The manifest fetched here only says which pages those are; actual chapter entry still fetches
 * the authoritative one, so progress and `pageVersion` are never stale. Neither request writes reading
 * progress.
 */
export function useWarmChapter(chapterId: number | null, active: boolean, count: number) {
  const known = useRef<{ chapterId: number; list: ReaderManifest } | null>(null)

  useEffect(() => {
    if (chapterId == null || !active || count <= 0) return
    let cancelled = false

    void (async () => {
      let list = known.current?.chapterId === chapterId ? known.current.list : null
      if (!list) {
        list = await api<ReaderManifest>(`/reader/chapter/${chapterId}`)
        if (cancelled) return
        known.current = { chapterId, list }
      }
      const { pageCount, pageVersion } = list
      // The page before the one it opens on may share a spread with it.
      const from = Math.max(0, openingPage(list) - 1)
      for (let i = from; i < Math.min(from + count, pageCount); i++) {
        const src = pageUrlNow(chapterId, i, false, pageVersion) ?? (await pageUrl(chapterId, i, false, pageVersion))
        if (cancelled) return
        void holdPage(src)
      }
    })().catch(() => {})

    return () => {
      cancelled = true
    }
  }, [chapterId, active, count])
}
