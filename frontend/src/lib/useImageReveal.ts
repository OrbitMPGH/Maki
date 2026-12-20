import { useCallback, useLayoutEffect, useRef, type RefObject, type SyntheticEvent } from 'react'
import { reduceMotion } from './a11yPrefs'

export function useImageReveal(src: string | null | undefined, skip = false, externalRef?: RefObject<HTMLImageElement | null>) {
  const ownRef = useRef<HTMLImageElement | null>(null)
  const elRef = externalRef ?? ownRef
  const skipRef = useRef(skip)
  skipRef.current = skip
  const ref = useCallback(
    (el: HTMLImageElement | null) => {
      elRef.current = el
      if (!skipRef.current) markPending(el)
    },
    [elRef],
  )
  useLayoutEffect(() => {
    const el = elRef.current
    if (!el || !src) {
      if (el) delete el.dataset.pending
      return
    }
    if (el.complete && el.naturalWidth > 0) recordLoaded(el.getAttribute('src'))
    if (skip || reduceMotion()) { delete el.dataset.pending; return }
    if (el.complete) { delete el.dataset.pending } else { el.dataset.pending = '' }
  }, [src, skip, elRef])
  return { ref, onLoad: rememberImage, onError: revealImage } as const
}
const MAX_LOADED = 2000
const loaded = new Set<string>()

function recordLoaded(src: string | null) {
  if (!src) return
  if (loaded.has(src)) { loaded.delete(src) } else if (loaded.size >= MAX_LOADED) {
    const oldest = loaded.values().next().value
    if (oldest !== undefined) loaded.delete(oldest)
  }
  loaded.add(src)
}

export function imageLoadedBefore(src: string | null | undefined): boolean { return src != null && loaded.has(src) }

function rememberImage(e: SyntheticEvent<HTMLImageElement>) { recordLoaded(e.currentTarget.getAttribute('src')); revealImage(e) }

function revealImage(e: SyntheticEvent<HTMLImageElement>) { delete e.currentTarget.dataset.pending }

function markPending(el: HTMLImageElement | null) { if (el && !el.complete && !reduceMotion()) el.dataset.pending = '' }
export const fadeInImage = { ref: markPending, onLoad: revealImage, 'data-fade': '' } as const
