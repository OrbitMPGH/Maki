import { useEffect, type RefObject } from 'react'
import { flushSync } from 'react-dom'

/** How long the rest of the screen is waited for once its first page is there. */
const REST_MS = 300

/**
 * Calls `onDrawn` once the Continuous strip of the chapter being opened stands where it was opened
 * and its pages on screen can be drawn. It only looks: the strip places and loads its pages on its own.
 */
export function useStripDrawn(rootRef: RefObject<HTMLElement | null>, active: boolean, onDrawn: () => void) {
  useEffect(() => {
    if (!active) return
    let since: number | null = null
    let place = ''
    // Decoded while the strip is still finding its place, or the picture would stay a frame longer for it.
    const decoded = new Map<HTMLImageElement, boolean>()
    let frame = requestAnimationFrame(function look(now) {
      const strip = rootRef.current?.querySelector(':scope > .reader-surface > .reader-continuous')
      const surface = strip?.parentElement
      if (strip && surface) {
        const { top, bottom } = surface.getBoundingClientRect()
        const pages = [...strip.querySelectorAll<HTMLImageElement>('img[data-page]')].filter((page) => {
          const box = page.getBoundingClientRect()
          return box.height > 0 && box.top < bottom && box.bottom > top
        })
        const failed = (page: HTMLImageElement) => page.hasAttribute('data-failed')
        // A page that could not be loaded shows its retry button, with no picture to wait for.
        const loaded = pages.filter((page) => page.hasAttribute('data-loaded') || failed(page))
        for (const page of loaded) {
          if (decoded.has(page) || failed(page)) continue
          decoded.set(page, false)
          const done = () => decoded.set(page, true)
          page.decode().then(done, done)
        }
        const first = pages.length > 0 && pages[0] === loaded[0]
        if (!first) since = null
        else since ??= now
        const stood = place
        place = `${surface.scrollTop}:${surface.scrollHeight}`
        const drawable = loaded.every((page) => failed(page) || decoded.get(page))
        if (since !== null && stood === place && drawable && (loaded.length === pages.length || now - since > REST_MS)) {
          // In this frame, not in the one after it.
          flushSync(onDrawn)
          return
        }
      }
      frame = requestAnimationFrame(look)
    })
    return () => cancelAnimationFrame(frame)
  }, [rootRef, active, onDrawn])
}
