/** Where a touch may start: closer to the window's edge it belongs to the system's own back swipe. */
const EDGE = 24
/** How far a finger goes before it is clear whether it scrolls or swipes. */
export const SWIPE_SLOP = 10

export function swipeMayStart(x: number, windowWidth: number): boolean {
  return x >= EDGE && x <= windowWidth - EDGE
}

/** How far toward the start edge: to the left, or to the right in a right-to-left language. */
export const swipeTravel = (dx: number, rtl: boolean) => (rtl ? dx : -dx)

/** What a finger that has moved this far means: not clear yet, a swipe, or something else to leave alone. */
export function swipeIntent(dx: number, dy: number, rtl: boolean): 'wait' | 'take' | 'leave' {
  if (Math.hypot(dx, dy) < SWIPE_SLOP) return 'wait'
  return swipeTravel(dx, rtl) > Math.abs(dy) * 1.5 ? 'take' : 'leave'
}

/** Whether letting go here carries it through: past 40% of the row, or a quick flick. `speed` in px per ms. */
export function swipeGoesThrough(travel: number, width: number, speed: number): boolean {
  return travel > width * 0.4 || (speed >= 0.5 && travel > EDGE)
}
