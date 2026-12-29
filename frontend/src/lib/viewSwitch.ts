import { flushSync } from 'react-dom'
import { reduceMotion } from './a11yPrefs'
import { DUR, EASE_MOVE_CSS, pacedMs } from './motion'

/**
 * The same items drawn another way (grid, list, table): the new view fades in while the old one fades out
 * where it stood. Nothing travels, since most items would only cross each other.
 */

/** Past this the new view shows wherever it is. */
const PLACE_PATIENCE_MS = 1500

const inView = ({ top, bottom, width }: DOMRect) => width > 0 && bottom > 0 && top < innerHeight

interface Seen {
  el: HTMLElement
  box: DOMRect
  /** What it stood in, up to the list, as shells: the styles of an item hang on them. */
  shells: Element[]
}

/** Copies of what stands around `el` within `list`, outermost first, that take up no room. */
function shellsOf(el: HTMLElement, list: HTMLElement): Element[] {
  const shells: Element[] = []
  for (let at = el.parentElement; at && at !== list; at = at.parentElement) {
    const shell = at.cloneNode(false) as HTMLElement
    for (const name of ['id', 'role', 'data-reflow', 'data-slide', 'data-group-by']) shell.removeAttribute(name)
    shell.style.display = 'contents'
    shells.unshift(shell)
  }
  return shells
}

/** The old items, which React has dropped by now, go back in for the fade: their pictures are drawn already. */
function oldView(list: HTMLElement, seen: Seen[]): HTMLElement {
  const layer = document.createElement('div')
  layer.className = 'view-switch-old'
  layer.inert = true
  layer.setAttribute('aria-hidden', 'true')
  const placed = new Map<string, Element>()
  for (const { el, box, shells } of seen) {
    if (el.isConnected) continue
    const key = shells.map((shell) => (shell as HTMLElement).className).join('/')
    let host = placed.get(key)
    if (!host) {
      host = shells.reduce<Element>((parent, shell) => parent.appendChild(shell), layer)
      placed.set(key, host)
    }
    el.removeAttribute('data-reflow')
    el.removeAttribute('data-series-id')
    Object.assign(el.style, {
      position: 'absolute',
      inset: `${box.top}px auto auto ${box.left}px`,
      width: `${box.width}px`,
      height: `${box.height}px`,
      margin: '0',
      boxSizing: 'border-box',
      transition: 'none',
    })
    host.append(el)
  }
  list.append(layer)
  return layer
}

/** The picture an item had in the old view stands in for the other size until that is loaded. */
function lendPictures(items: Iterable<HTMLElement>, pictures: Map<string, string>) {
  for (const item of items) {
    const img = item.querySelector('img')
    const frame = img?.parentElement
    const had = pictures.get(item.dataset.seriesId ?? '')
    if (!img || !frame || !had || (img.complete && img.naturalWidth > 0)) continue
    frame.style.background = `center / cover url("${had.replaceAll('"', '%22')}")`
    const giveBack = () => window.setTimeout(() => frame.style.removeProperty('background'), pacedMs(DUR.slow))
    img.addEventListener('load', giveBack, { once: true })
    img.addEventListener('error', giveBack, { once: true })
  }
}

/** Ends the switch that is still under way. */
let endLast = () => {}

/**
 * Draws the other view with `change`, which has to keep the reader's place itself. `placed` is asked right
 * after: where that takes a few frames more, the old view stands until its promise resolves.
 */
export function switchView(list: HTMLElement | null, change: () => void, placed: () => Promise<void> | null = () => null) {
  endLast()
  if (!list || reduceMotion()) {
    change()
    return
  }
  const items = [...list.querySelectorAll<HTMLElement>('[data-series-id]')]
  const pictures = new Map<string, string>()
  const seen: Seen[] = []
  for (const el of items) {
    const box = el.getBoundingClientRect()
    const img = el.querySelector('img')
    if (img && img.naturalWidth > 0) pictures.set(el.dataset.seriesId!, img.currentSrc || img.src)
    if (inView(box)) seen.push({ el, box, shells: shellsOf(el, list) })
  }
  flushSync(change)
  if (!list.isConnected) return
  const lend = () => lendPictures(list.querySelectorAll<HTMLElement>('[data-series-id]'), pictures)
  lend()
  // A long list draws its rows once it has been scrolled to its place.
  const late = new MutationObserver(lend)
  late.observe(list, { childList: true, subtree: true })
  const timing = { duration: pacedMs(DUR.medium), easing: EASE_MOVE_CSS, fill: 'both' as const }
  const fades = [...list.children].map((part) => part.animate({ opacity: [0, 1] }, timing))
  const old = oldView(list, seen)
  fades.push(old.animate({ opacity: [1, 0] }, timing))

  const end = () => {
    window.clearTimeout(timer)
    late.disconnect()
    old.remove()
    for (const fade of fades) fade.cancel()
    list.style.removeProperty('pointer-events')
    if (endLast === end) endLast = () => {}
  }
  const start = () => {
    window.clearTimeout(timer)
    list.style.removeProperty('pointer-events')
    for (const fade of fades) fade.play()
  }
  const timer = window.setTimeout(start, PLACE_PATIENCE_MS)
  endLast = end
  void Promise.all(fades.map((fade) => fade.finished)).then(end, () => {})
  const waits = placed()
  if (!waits) {
    window.clearTimeout(timer)
    return
  }
  for (const fade of fades) fade.pause()
  // What stands there to the eye is the old view, and a press would go to the new one.
  list.style.pointerEvents = 'none'
  void waits.then(() => {
    if (endLast === end) start()
  })
}
