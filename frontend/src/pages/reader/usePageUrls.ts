import { useEffect, useMemo, useRef, useState } from 'react'
import { api, apiRootNow, getInitialize } from '../../api/client'
import { pageUrl, pageUrlNow, type ReaderManifest } from '../../api/reader'
import { avifSupport, avifSupportNow } from '../../lib/avifSupport'
import { holdPage, retainHeldPages } from './pageBlobs'

const EMPTY_URLS: string[] = []

export function usePageUrls(chapterId: number, pageCount: number, version: string | undefined, thumb = false, enabled = true) {
  const [ready, setReady] = useState(() => apiRootNow() !== null && (thumb || avifSupportNow() !== null))
  const [attempt, setAttempt] = useState(0)
  useEffect(() => {
    if (ready || !enabled || !pageCount) return
    let cancelled = false
    let retryTimer: ReturnType<typeof setTimeout> | undefined
    void Promise.all([getInitialize(), thumb ? null : avifSupport()]).then(
      () => { if (!cancelled) setReady(true) },
      () => {
        if (cancelled) return
        retryTimer = setTimeout(() => { if (!cancelled) setAttempt((n) => n + 1) }, 1500)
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

export function pagesFrom(page: number, count: number): number[] { return count <= 0 ? [] : Array.from({ length: count + 1 }, (_, i) => page + i) }

export function usePreload(urls: string[], pages: number[], onMeasure?: (index: number, image: HTMLImageElement) => void) {
  const decoded = useRef(new Map<string, HTMLImageElement>())
  const measure = useRef(onMeasure)
  measure.current = onMeasure
  useEffect(() => retainHeldPages(), [])
  useEffect(() => {
    const images = decoded.current
    return () => {
      for (const image of images.values()) { image.onload = null; image.src = '' }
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
        void image.decode().catch(() => {})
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

export function useWarmChapter(chapterId: number | null, active: boolean, count: number) {
  const known = useRef<{ chapterId: number; pageCount: number; version: string } | null>(null)
  useEffect(() => {
    if (chapterId == null || !active || count <= 0) return
    let cancelled = false
    void (async () => {
      let info = known.current?.chapterId === chapterId ? known.current : null
      if (!info) {
        const manifest = await api<ReaderManifest>(`/reader/chapter/${chapterId}`)
        if (cancelled) return
        info = { chapterId, pageCount: manifest.pageCount, version: manifest.pageVersion }
        known.current = info
      }
      for (let i = 0; i < Math.min(count, info.pageCount); i++) {
        const src = pageUrlNow(chapterId, i, false, info.version) ?? (await pageUrl(chapterId, i, false, info.version))
        if (cancelled) return
        void holdPage(src)
      }
    })().catch(() => {})
    return () => { cancelled = true }
  }, [chapterId, active, count])
}
