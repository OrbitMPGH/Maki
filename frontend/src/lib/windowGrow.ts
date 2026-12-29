import type { CoverSourceItem } from './coverSrcSet'
import { copyCover, farApart, placeOf, type CoverCopy, type CoverPlace } from './coverCopy'
import { DUR, EASE_MOVE_CSS, PAGE, pacedMs } from './motion'
import { motionEnabled, prefersReducedMotion } from './motionPrefs'
import { onScreen, pressedElement } from './pageTransition'

/**
 * A cover growing into the poster of the window it opens, and back into its card when the window closes
 * (DiscoverDetailModal). The pressed cover is found in the page rather than handed over by each of the
 * places that open the window: it is the one near the press that shows this title's picture.
 */

/** Above the window (1000) and the full-screen list it can open over. */
const OVER_WINDOWS = 1001
/** How far up from the press the cover may stand: a button beside it, or a row around both. */
const LEVELS = 6
const PATIENCE_MS = 1500

export interface PressedCover {
  /** The clipping box of the cover, or the image itself. */
  el: HTMLElement
  img: HTMLImageElement
  src: string
}

/** One picture has many addresses: MangaBaka's comes in several sizes and as WebP. */
const pictureOf = (url: string) => /\/imgproxy\/plain\/[^/]+\/([\w-]+)/.exec(url)?.[1] ?? url.split('?')[0]

/** The box that clips the picture, when that is all it holds. */
function frameOf(img: HTMLImageElement): HTMLElement {
  const box = img.parentElement
  if (!box) return img
  const [a, b] = [box.getBoundingClientRect(), img.getBoundingClientRect()]
  return getComputedStyle(box).overflow !== 'visible' && Math.abs(a.width - b.width) < 8 && Math.abs(a.height - b.height) < 8
    ? box
    : img
}

const mayGrow = () => motionEnabled('coverMorph') && !prefersReducedMotion()

export function pressedCover(item: CoverSourceItem): PressedCover | null {
  const pressed = mayGrow() ? pressedElement() : null
  if (!pressed) return null
  const pictures = new Set(
    [item.coverUrl, item.thumbUrl, item.thumbUrlHiDpi].filter((url) => url != null).map((url) => pictureOf(new URL(url, location.href).href)),
  )
  for (let el: Element | null = pressed, level = 0; el && level <= LEVELS; el = el.parentElement, level++) {
    for (const img of el instanceof HTMLImageElement ? [el] : el.querySelectorAll('img')) {
      const src = img.currentSrc || img.src
      if (src && img.naturalWidth > 0 && pictures.has(pictureOf(src)) && inSight(img)) return { el: frameOf(img), img, src }
    }
  }
  return null
}

/** On screen, and not scrolled out of the row or list it stands in. */
function inSight(el: Element): boolean {
  if (!onScreen(el)) return false
  const box = el.getBoundingClientRect()
  const [x, y] = [box.left + box.width / 2, box.top + box.height / 2]
  for (let at = el.parentElement; at && at !== document.body; at = at.parentElement) {
    if (getComputedStyle(at).overflow === 'visible') continue
    const clip = at.getBoundingClientRect()
    if (x < clip.left || x > clip.right || y < clip.top || y > clip.bottom) return false
  }
  return true
}

/** Where `el` will stand once the window around it has opened, which is still on its way there. */
function restingPlace(el: Element, moving: Element): CoverPlace {
  const { e, f } = new DOMMatrixReadOnly(getComputedStyle(moving).transform)
  const place = placeOf(el)
  return { ...place, left: place.left - e, top: place.top - f }
}

/** The poster with the blurred stand-in behind it, which beside the copy would read as a second cover. */
const slotOf = (poster: HTMLElement) => poster.closest<HTMLElement>('.hero-poster-frame') ?? poster

/** The copy in the air. Another window, or this one again, takes its place. */
let air: { copy: CoverCopy; end: () => void } | null = null

function send(src: string, at: CoverPlace, hidden: HTMLElement[]): { copy: CoverCopy; end: () => void } {
  air?.end()
  const copy = copyCover(src, at, OVER_WINDOWS)
  for (const el of hidden) el.style.visibility = 'hidden'
  const timer = window.setTimeout(() => flight.end(), PATIENCE_MS)
  const flight = {
    copy,
    end: () => {
      if (air !== flight) return
      air = null
      window.clearTimeout(timer)
      for (const el of hidden) el.style.removeProperty('visibility')
      copy.fade()
    },
  }
  air = flight
  return flight
}

/** The pressed cover travels to the poster while the window opens around it, and the words follow. */
export function growInto({ cover, poster, frame, words }: {
  cover: PressedCover
  poster: HTMLImageElement
  /** What moves as the window opens. */
  frame: HTMLElement
  words: (Element | null)[]
}): () => void {
  let to = restingPlace(poster, frame)
  // A phone's sheet has no poster.
  if (to.width === 0) return () => {}
  const flight = send(cover.src, placeOf(cover.el), [slotOf(poster), cover.img])
  flight.copy.flyTo(to)
  const time = pacedMs(PAGE.coverFlight)
  for (const el of words) {
    el?.animate({ opacity: [0, 1] }, { duration: pacedMs(DUR.medium), delay: Math.round((time * 2) / 3), easing: EASE_MOVE_CSS, fill: 'backwards' })
  }
  // The window grows from its middle as its details arrive, and takes the poster with it.
  const follow = new ResizeObserver(() => {
    const next = restingPlace(poster, frame)
    // Turned into a phone's sheet on the way: the copy lands where the poster was.
    if (next.width === 0 || !farApart(to, next)) return
    to = next
    flight.copy.flyTo(to)
  })
  follow.observe(frame)
  void flight.copy.landed().then(async () => {
    await Promise.race([poster.decode().catch(() => {}), new Promise((resolve) => setTimeout(resolve, 300))])
    follow.disconnect()
    const away = air === flight
    flight.end()
    // Back in its card, behind the window.
    if (away) cover.img.animate({ opacity: [0, 1] }, { duration: pacedMs(DUR.base), easing: EASE_MOVE_CSS })
  })
  return () => {
    follow.disconnect()
    flight.end()
  }
}

/** The poster travels back to the card it came from, when both are in sight. */
export function shrinkInto(cover: PressedCover, poster: HTMLImageElement) {
  if (!mayGrow() || !cover.img.isConnected || !inSight(cover.img) || !inSight(poster)) return
  const src = cover.img.currentSrc || cover.img.src
  if (pictureOf(src) !== pictureOf(cover.src)) return
  const flight = send(poster.currentSrc || src, placeOf(poster), [slotOf(poster), cover.img])
  flight.copy.flyTo(placeOf(cover.el))
  void flight.copy.landed().then(flight.end)
}
