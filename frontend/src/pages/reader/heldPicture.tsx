import '../../styles/reader.css'
import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react'

// iOS draws nothing on a canvas past 16.7 million pixels.
const CANVAS_MAX_PIXELS = 16_777_216

export interface HeldPicture {
  /** The chapter being opened, the only one this is ever shown for. */
  chapterId: number
  copy: HTMLElement
  scroll: { top: number; left: number }
  ground: string
}

/** The chapter asked for and not on screen yet, as far as the chapter being left knows it. */
export interface OpeningChapter {
  chapterId: number
  /** Null for one it has no name for. */
  label: string | null
  /** Turning back into the chapter before. */
  back: boolean
  seriesTitle: string
  coverUrl: string | null
}

/**
 * A still copy of what a reader element shows: its layout and its pixels, with nothing of the chapter
 * it came from. Images become canvases drawn on the spot, so none is fetched or decoded again.
 */
export function takePicture(source: HTMLElement): HTMLElement {
  const copy = source.cloneNode(true) as HTMLElement
  const originals = [source, ...source.querySelectorAll<HTMLElement>('*')]
  const twins = [copy, ...copy.querySelectorAll<HTMLElement>('*')]
  originals.forEach((original, i) => {
    const twin = twins[i]
    for (const name of ['id', 'data-page', 'data-reveal', 'role', 'aria-label']) twin.removeAttribute(name)
    if (original.classList.contains('reader-paged')) {
      // A swipe over the chapter's edge leaves its page part of the way out.
      twin.style.translate = ''
      twin.style.opacity = ''
    }
    const image = original instanceof HTMLImageElement
    if (!image && !(original instanceof HTMLCanvasElement)) return
    const { display, visibility } = getComputedStyle(original)
    if (display === 'none' || visibility === 'hidden') {
      twin.remove()
      return
    }
    const width = image ? original.naturalWidth : original.width
    const height = image ? original.naturalHeight : original.height
    if ((image && !original.complete) || width === 0 || height === 0 || width * height > CANVAS_MAX_PIXELS) return
    const canvas = image ? document.createElement('canvas') : (twin as HTMLCanvasElement)
    if (image) {
      canvas.width = width
      canvas.height = height
      canvas.className = original.className
      canvas.style.cssText = original.style.cssText
      twin.replaceWith(canvas)
    } else if (!original.classList.contains('reader-enhanced')) {
      // The blank canvas that only gives a trimmed page its size.
      return
    }
    canvas.getContext('2d')?.drawImage(original, 0, 0)
  })
  return copy
}

/**
 * The page a chapter was left on, kept in sight until the next chapter can draw its own. It is only
 * a picture: everything the reader knows already belongs to the new chapter.
 */
export function useHeldPicture(chapterId: number) {
  const [held, setHeld] = useState<HeldPicture | null>(null)
  /** From the moment another chapter is asked for until its first page can be drawn. */
  const [opening, setOpening] = useState<OpeningChapter | null>(null)
  /** Takes the picture for `target`, just before the address changes to it. */
  const hold = useCallback((target: number, root: HTMLElement | null) => {
    const source = root?.querySelector<HTMLElement>(':scope > .reader-surface, :scope > .reader-end')
    setHeld(
      root && source
        ? {
            chapterId: target,
            copy: takePicture(source),
            scroll: { top: source.scrollTop, left: source.scrollLeft },
            ground: getComputedStyle(root).backgroundColor,
          }
        : null,
    )
  }, [])
  const release = useCallback(() => {
    setHeld(null)
    // The chapter being left still turns pages while its last write goes out, and each one calls this.
    setOpening((next) => (next?.chapterId === chapterId ? null : next))
  }, [chapterId])
  useEffect(() => {
    setHeld((picture) => (picture && picture.chapterId !== chapterId ? null : picture))
    setOpening((next) => (next && next.chapterId !== chapterId ? null : next))
  }, [chapterId])
  return { held: held?.chapterId === chapterId ? held : null, hold, release, opening, open: setOpening }
}

export function HeldPage({ picture }: { picture: HeldPicture }) {
  const ref = useRef<HTMLDivElement>(null)
  useLayoutEffect(() => {
    const el = ref.current
    if (!el) return
    el.replaceChildren(picture.copy)
    picture.copy.scrollTop = picture.scroll.top
    picture.copy.scrollLeft = picture.scroll.left
    return () => el.replaceChildren()
  }, [picture])
  return <div ref={ref} className="reader-held" style={{ background: picture.ground }} aria-hidden inert />
}
