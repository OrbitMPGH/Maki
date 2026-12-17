import { useCallback, useLayoutEffect, useRef, type RefObject, type SyntheticEvent } from 'react'
import { reduceMotion } from './a11yPrefs'

/**
 * Fades an image in once it finishes loading without flashing cached images or re-rendering per cover.
 * The fade runs when the image mounts and again whenever `src` changes, so a caller that swaps the
 * URL for a sharper copy of the same picture passes a key that stays put across the swap instead.
 * `externalRef`, when given, is kept pointing at the image.
 */
export function useImageReveal(
  src: string | null | undefined,
  skip = false,
  externalRef?: RefObject<HTMLImageElement | null>,
) {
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
    if (skip || reduceMotion()) {
      delete el.dataset.pending
      return
    }
    if (el.complete) {
      delete el.dataset.pending
    } else {
      el.dataset.pending = ''
    }
  }, [src, skip, elRef])

  return { ref, onLoad: rememberImage, onError: revealImage } as const
}

const MAX_LOADED = 2000
const loaded = new Set<string>()

function recordLoaded(src: string | null) {
  if (!src) return
  if (loaded.has(src)) {
    loaded.delete(src)
  } else if (loaded.size >= MAX_LOADED) {
    const oldest = loaded.values().next().value
    if (oldest !== undefined) loaded.delete(oldest)
  }
  loaded.add(src)
}

/**
 * Whether an image from `useImageReveal` has already loaded this session. A card that comes back
 * (a library filter widening again) can then load and decode it at once instead of painting a
 * blank frame while a lazy, async image catches up.
 */
export function imageLoadedBefore(src: string | null | undefined): boolean {
  return src != null && loaded.has(src)
}

function rememberImage(e: SyntheticEvent<HTMLImageElement>) {
  recordLoaded(e.currentTarget.getAttribute('src'))
  revealImage(e)
}

function revealImage(e: SyntheticEvent<HTMLImageElement>) {
  delete e.currentTarget.dataset.pending
}

function markPending(el: HTMLImageElement | null) {
  if (el && !el.complete && !reduceMotion()) el.dataset.pending = ''
}

/**
 * Hook-free `useImageReveal` for covers drawn in a loop, with the slower fade meant for crossing
 * over a ThumbHash painted on the frame behind the image. Covers a list keys by item; a changed
 * `src` on the same element is not faded. No `onError`: `coverFallback` answers every failure with
 * another `src`, and revealing on the error would show that one without the fade.
 */
export const fadeInImage = {
  ref: markPending,
  onLoad: revealImage,
  'data-fade': '',
} as const
