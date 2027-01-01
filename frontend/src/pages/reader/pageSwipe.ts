/** The space between the page and the one beside it while they are dragged, in screen pixels. */
export const PAGE_GAP = 12

/** Where a spread stands beside the one on screen, in the unscaled pixels of `.reader-paged`. */
export interface BesidePlace {
  /** Its near edge, from the left edge of `.reader-paged`: the right one for a spread on the left. */
  x: number
  top: number
  height: number
}

export interface Beside {
  left: BesidePlace | null
  right: BesidePlace | null
}

/**
 * What the gestures (`usePagedGestures`) and the pages (`PagedView`) tell each other while a finger
 * drags: which spreads stand beside the one on screen, and that one of them has become the page.
 */
export class PageSwipe {
  private view: Beside | null = null
  private listeners = new Set<() => void>()

  /**
   * Set while the turn a drag ended in is handed over. Called once the pages are in place, before the
   * first frame with them: puts the scroll and the offset right. True to hold on to the right edge.
   */
  land: (() => boolean) | null = null
  /** Ends a drag without its turn: the pages were changed from elsewhere. */
  stop: () => void = () => {}

  readonly subscribe = (listener: () => void) => {
    this.listeners.add(listener)
    return () => {
      this.listeners.delete(listener)
    }
  }
  readonly get = () => this.view
  show(view: Beside | null) {
    if (view === this.view) return
    this.view = view
    for (const listener of this.listeners) listener()
  }
}
