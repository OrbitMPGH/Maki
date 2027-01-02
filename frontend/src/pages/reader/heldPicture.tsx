import '../../styles/reader'
import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react'
import { reduceMotion } from '../../lib/a11yPrefs'
import { DUR, EASE_CSS, EASE_MOVE_CSS, MOVE, pacedMs } from '../../lib/motion'

// iOS draws nothing on a canvas past 16.7 million pixels.
const CANVAS_MAX_PIXELS = 16_777_216
/** How long the picture outlasts its own movement, so that never ends with the picture gone. */
const LEAVE_GRACE_MS = 60

export interface HeldPicture {
  /** The chapter being opened, the only one this is ever shown for. */
  chapterId: number
  copy: HTMLElement
  scroll: { top: number; left: number }
  ground: string
  /** Turning back: the pages move the other way. */
  back: boolean
  /** The chapter's own page is there, and the picture is on its way out. */
  leaving?: boolean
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

/** Where an element is painted, in the screen's own pixels. */
function paintedAt(el: Element) {
  const box = el.getBoundingClientRect()
  const px = (length: number) => Math.round(length * devicePixelRatio)
  return { left: px(box.left), top: px(box.top), right: px(box.right), bottom: px(box.bottom) }
}

function canvasOf(width: number, height: number, draw: (ctx: CanvasRenderingContext2D) => void, canvas = document.createElement('canvas')) {
  canvas.width = width
  canvas.height = height
  const ctx = canvas.getContext('2d')
  if (ctx) {
    ctx.imageSmoothingQuality = 'medium'
    draw(ctx)
  }
  return canvas
}

/**
 * What a Continuous strip shows, and nothing of it that is off screen: a chapter can be eighty pages
 * long. Each page's part lies where the page did, and so does a heading between two chapters.
 */
function takeStrip(source: HTMLElement, strip: Element): HTMLElement {
  const copy = document.createElement('div')
  copy.className = 'reader-held-strip'
  const frame = paintedAt(source)
  const right = frame.left + Math.round(source.clientWidth * devicePixelRatio)
  const bottom = frame.top + Math.round(source.clientHeight * devicePixelRatio)
  for (const page of strip.querySelectorAll<HTMLImageElement | HTMLCanvasElement>('img, canvas')) {
    const image = page instanceof HTMLImageElement
    if (image ? !page.complete || page.naturalWidth === 0 : page.width === 0) continue
    if (page.classList.contains('reader-page') && !page.hasAttribute('data-loaded')) continue
    const box = paintedAt(page)
    // A page cut short is seen in the box around it.
    const cut = page.closest('[data-cut]')
    const seen = cut ? paintedAt(cut) : box
    const x = Math.max(box.left, frame.left)
    const y = Math.max(box.top, seen.top, frame.top)
    const width = Math.min(box.right, right) - x
    const height = Math.min(box.bottom, seen.bottom, bottom) - y
    if (width <= 0 || height <= 0 || width * height > CANVAS_MAX_PIXELS) continue
    if (getComputedStyle(page).visibility === 'hidden') continue
    const canvas = canvasOf(width, height, (ctx) =>
      ctx.drawImage(page, box.left - x, box.top - y, box.right - box.left, box.bottom - box.top),
    )
    Object.assign(canvas.style, {
      left: `${(x - frame.left) / devicePixelRatio}px`,
      top: `${(y - frame.top) / devicePixelRatio}px`,
      width: `${width / devicePixelRatio}px`,
      height: `${height / devicePixelRatio}px`,
      filter: page.style.filter,
    })
    copy.append(canvas)
  }
  const view = source.getBoundingClientRect()
  for (const heading of strip.querySelectorAll<HTMLElement>('.reader-divider')) {
    const box = heading.getBoundingClientRect()
    if (box.height === 0 || box.bottom <= view.top || box.top >= view.bottom) continue
    const twin = heading.cloneNode(true) as HTMLElement
    Object.assign(twin.style, {
      position: 'absolute',
      left: `${box.left - view.left}px`,
      top: `${box.top - view.top}px`,
      width: `${heading.offsetWidth}px`,
      transform: `scale(${box.width / heading.offsetWidth})`,
      transformOrigin: 'left top',
    })
    copy.append(twin)
  }
  return copy
}

/**
 * A still copy of what a reader element shows: its layout and its pixels, with nothing of the chapter
 * it came from. Images become canvases drawn on the spot, so none is fetched or decoded again.
 */
export function takePicture(source: HTMLElement): HTMLElement {
  const strip = source.querySelector('.reader-continuous')
  if (strip) return takeStrip(source, strip)
  const copy = source.cloneNode(true) as HTMLElement
  const originals = [source, ...source.querySelectorAll<HTMLElement>('*')]
  const twins = [copy, ...copy.querySelectorAll<HTMLElement>('*')]
  originals.forEach((original, i) => {
    const twin = twins[i]
    for (const name of ['id', 'data-page', 'data-reveal', 'role', 'aria-label']) twin.removeAttribute(name)
    if (original.classList.contains('reader-paged')) {
      // A swipe over the chapter's edge leaves its page part of the way out, and it goes on from there.
      twin.style.opacity = ''
    }
    if (original.closest('[data-beside]')) return
    const image = original instanceof HTMLImageElement
    if (!image && !(original instanceof HTMLCanvasElement)) return
    const { display, visibility } = getComputedStyle(original)
    if (display === 'none' || visibility === 'hidden') {
      twin.remove()
      return
    }
    const width = image ? original.naturalWidth : original.width
    const height = image ? original.naturalHeight : original.height
    if ((image && !original.complete) || width === 0 || height === 0) return
    // The blank canvas that only gives a trimmed page its size.
    if (!image && !original.classList.contains('reader-enhanced')) return
    const box = paintedAt(original)
    // Drawn at half its size or less, a page is smoothed before it is made smaller, which a canvas scaled
    // by the browser is not. Above that the page's own pixels are the closer match.
    const shrunk = (box.right - box.left) * 2 <= width
    const across = shrunk ? box.right - box.left : width
    const down = shrunk ? box.bottom - box.top : height
    if (across * down > CANVAS_MAX_PIXELS) return
    const canvas = image ? document.createElement('canvas') : (twin as HTMLCanvasElement)
    canvasOf(across, down, (ctx) => ctx.drawImage(original, 0, 0, across, down), canvas)
    if (image) {
      canvas.className = original.className
      canvas.style.cssText = original.style.cssText
      if (original.classList.contains('reader-page')) {
        const size = getComputedStyle(original)
        Object.assign(canvas.style, { width: size.width, height: size.height, maxWidth: 'none' })
      }
      twin.replaceWith(canvas)
    }
  })
  for (const beside of copy.querySelectorAll('[data-beside]')) beside.remove()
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
  const hold = useCallback((target: number, root: HTMLElement | null, back = false) => {
    const source = root?.querySelector<HTMLElement>(':scope > .reader-surface, :scope > .reader-end')
    setHeld(
      root && source
        ? {
            chapterId: target,
            copy: takePicture(source),
            scroll: { top: source.scrollTop, left: source.scrollLeft },
            ground: getComputedStyle(root).backgroundColor,
            back,
          }
        : null,
    )
  }, [])
  /** The first page can be drawn: the picture makes way for it. */
  const release = useCallback(() => {
    // The chapter being left still turns pages while its last write goes out, and each one calls this.
    setHeld((picture) =>
      picture?.chapterId === chapterId && !picture.leaving ? { ...picture, leaving: true } : picture,
    )
    setOpening((next) => (next?.chapterId === chapterId ? null : next))
  }, [chapterId])
  useEffect(() => {
    setHeld((picture) => (picture && picture.chapterId !== chapterId ? null : picture))
    setOpening((next) => (next && next.chapterId !== chapterId ? null : next))
  }, [chapterId])
  useEffect(() => {
    if (!held?.leaving) return
    const timer = setTimeout(
      () => setHeld((picture) => (picture === held ? null : picture)),
      pacedMs(DUR.slide) + LEAVE_GRACE_MS,
    )
    return () => clearTimeout(timer)
  }, [held])
  return { held: held?.chapterId === chapterId ? held : null, hold, release, opening, open: setOpening }
}

/**
 * The held picture, and how it makes way: it fades off the page under it while the two move one step
 * apart, the new one coming in from the side the reading goes. `axis` and `toward` say which that is
 * for a chapter further on: 1 for the right and from below.
 */
export function HeldPage({ picture, axis = 'x', toward = 1 }: { picture: HeldPicture; axis?: 'x' | 'y'; toward?: 1 | -1 }) {
  const ref = useRef<HTMLDivElement>(null)
  const { copy, scroll, back, leaving = false } = picture
  useLayoutEffect(() => {
    const el = ref.current
    if (!el) return
    el.replaceChildren(copy)
    copy.scrollTop = scroll.top
    copy.scrollLeft = scroll.left
    return () => el.replaceChildren()
  }, [copy, scroll])
  useLayoutEffect(() => {
    const el = ref.current
    if (!leaving || !el || typeof el.animate !== 'function') return
    const page = el.parentElement?.querySelector(':scope > .reader-surface')
    const step = reduceMotion() ? 0 : MOVE.step * (back ? -toward : toward)
    const at = (px: number) => ({ translate: axis === 'x' ? `${px}px 0` : `0 ${px}px` })
    const move = { duration: pacedMs(DUR.slide), easing: EASE_CSS }
    const running = [
      el.animate([{ opacity: 1 }, { opacity: 0 }], {
        duration: pacedMs(DUR.medium),
        easing: EASE_MOVE_CSS,
        fill: 'forwards',
      }),
    ]
    if (step !== 0) {
      const old = copy.querySelector('.reader-end-body') ?? copy
      running.push(old.animate([at(0), at(-step)], { ...move, fill: 'forwards' }))
      if (page) running.push(page.animate([at(step), at(0)], move))
    }
    return () => {
      for (const animation of running) animation.cancel()
    }
  }, [leaving, back, copy, axis, toward])
  return <div ref={ref} className="reader-held" style={{ background: picture.ground }} aria-hidden inert />
}
