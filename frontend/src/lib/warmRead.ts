import type { WarmOptions } from './warmChapter'
import { skipSpeculativeFetch } from './routePreload'

/** How long a pointer or the keyboard focus rests on a Read button before its chapter starts loading. */
export const WARM_DELAY_MS = 80
/** The same under a finger: long enough for a touch that turns into a scroll to be told apart. */
export const WARM_TOUCH_MS = 40
/** A finger that moves this far is scrolling. */
const SCROLL_PX = 8

const OPENERS = 'a[href^="/read/"], [data-read]'

/** What a link into the reader, or a button marked `data-read="chapter"` or `"chapter:page"`, opens. */
function opens(opener: Element): ({ chapterId: number } & WarmOptions) | null {
  if (opener.matches(':disabled')) return null
  const mark = opener.getAttribute('data-read')
  if (mark !== null) {
    const [chapter, page] = mark.split(':')
    return /^\d+$/.test(chapter) ? { chapterId: Number(chapter), page: page ? Number(page) : undefined } : null
  }
  const { pathname, searchParams } = new URL((opener as HTMLAnchorElement).href)
  const chapter = /^\/read\/(\d+)$/.exec(pathname)?.[1]
  const page = Number(searchParams.get('page'))
  return chapter ? { chapterId: Number(chapter), page: Number.isInteger(page) && page > 0 ? page - 1 : undefined } : null
}

const openerAt = (target: EventTarget | null) => (target instanceof Element ? target.closest(OPENERS) : null)

/** The one opener a pointer, or the focus, is on. */
class Rest {
  private at: Element | null = null
  private timer: ReturnType<typeof setTimeout> | undefined
  private cancel = () => {}

  on(opener: Element | null, delay: number) {
    if (opener === this.at) return
    this.leave()
    if (!opener) return
    this.at = opener
    this.timer = setTimeout(() => this.start(), delay)
  }
  /** Leaves the opener, and stops what has not started loading. */
  leave() {
    clearTimeout(this.timer)
    this.timer = undefined
    this.cancel()
    this.cancel = () => {}
    this.at = null
  }
  /** Leaves it pressed: what the press opens is loaded, from now on if it was not yet. */
  press() {
    if (this.timer !== undefined) this.start()
    this.cancel = () => {}
    this.at = null
  }
  private start() {
    clearTimeout(this.timer)
    this.timer = undefined
    const target = this.at?.isConnected ? opens(this.at) : null
    if (!target || skipSpeculativeFetch()) return
    let left = false
    let stop = () => {}
    this.cancel = () => {
      left = true
      stop()
    }
    import('./warmChapter').then(
      ({ warmChapter }) => {
        if (!left) stop = warmChapter(target.chapterId, target)
      },
      () => {},
    )
  }
}

/**
 * Starts loading the chapter behind every link into the reader, and behind every button marked
 * `data-read`, once the mouse or the keyboard focus rests on it or a finger lands on it. One set of
 * listeners for the whole app, so a table of two hundred chapters has none of its own. Returns a cancel.
 */
export function warmReadOnIntent(): () => void {
  const pointer = new Rest()
  const focus = new Rest()
  let finger: { id: number; x: number; y: number } | null = null

  const listeners: { [K in keyof DocumentEventMap]?: (event: DocumentEventMap[K]) => void } = {
    pointerover: (event) => {
      if (event.pointerType !== 'touch') pointer.on(openerAt(event.target), WARM_DELAY_MS)
    },
    pointerout: (event) => {
      if (event.pointerType !== 'touch' && event.relatedTarget === null) pointer.leave()
    },
    pointerdown: (event) => {
      if (event.pointerType !== 'touch') return
      finger = { id: event.pointerId, x: event.clientX, y: event.clientY }
      pointer.on(openerAt(event.target), WARM_TOUCH_MS)
    },
    pointermove: (event) => {
      if (event.pointerId !== finger?.id) return
      if (Math.hypot(event.clientX - finger.x, event.clientY - finger.y) <= SCROLL_PX) return
      finger = null
      pointer.leave()
    },
    pointerup: (event) => {
      if (event.pointerId !== finger?.id) return
      finger = null
      pointer.press()
    },
    pointercancel: (event) => {
      if (event.pointerId !== finger?.id) return
      finger = null
      pointer.leave()
    },
    focusin: (event) => {
      const opener = openerAt(event.target)
      focus.on(opener?.matches(':focus-visible') ? opener : null, WARM_DELAY_MS)
    },
    focusout: () => focus.leave(),
  }
  const options = { capture: true, passive: true }
  const entries = Object.entries(listeners) as [string, EventListener][]
  for (const [type, listener] of entries) document.addEventListener(type, listener, options)
  return () => {
    pointer.leave()
    focus.leave()
    for (const [type, listener] of entries) document.removeEventListener(type, listener, options)
  }
}
