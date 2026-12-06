import { useCallback, useLayoutEffect, useRef, type SyntheticEvent } from 'react'
import { reduceMotion } from './a11yPrefs'

/**
 * Fades an image in once it finishes loading without flashing cached images or re-rendering per cover.
 */
export function useImageReveal(src: string | null | undefined, skip = false) {
  const ref = useRef<HTMLImageElement | null>(null)

  useLayoutEffect(() => {
    const el = ref.current
    if (!el || !src || skip || reduceMotion()) {
      if (el) delete el.dataset.pending
      return
    }
    if (el.complete) {
      delete el.dataset.pending
    } else {
      el.dataset.pending = ''
    }
  }, [src, skip])

  const reveal = useCallback((e: SyntheticEvent<HTMLImageElement>) => {
    delete e.currentTarget.dataset.pending
  }, [])

  return { ref, onLoad: reveal, onError: reveal } as const
}
