import { type RefObject, useCallback, useLayoutEffect, useRef, useState } from 'react'
import { flushSync } from 'react-dom'

/**
 * How far a row of buttons has to fold to stay on one line: 0 folds nothing, and each level up folds
 * one more label (the caller decides which). Measured, not set by breakpoints, because the labels
 * change length with the chapter, the count and the language.
 *
 * The width the row needs at each level is remembered from when it was last drawn, so it unfolds
 * only to a level known to fit and never flickers between two. `key` names what the labels say; when
 * it changes the remembered widths are dropped and the row tries to unfold again. Checks run in a
 * layout effect, and a resize commits its fold synchronously, so either way the fold settles before
 * the frame is painted. A resize left to React's scheduler painted one frame with the row wrapped,
 * which bounced everything under it (the chapter map widening the Progress card).
 *
 * `within` is for a row that is only as wide as its buttons: the element whose width it may take.
 */
export function useRowFold(row: RefObject<HTMLElement | null>, levels: number, key: string, enabled: boolean, within: RefObject<HTMLElement | null> = row): number {
  const [level, setLevel] = useState(0)
  const widths = useRef(new Map<number, number>())
  const lastKey = useRef(key)

  const check = useCallback((sync = false) => {
    const apply = (next: number) => (sync ? flushSync(() => setLevel(next)) : setLevel(next))
    const el = row.current
    const outer = within.current
    if (!el || !outer || !enabled) return
    if (lastKey.current !== key) {
      lastKey.current = key
      widths.current.clear()
    }
    const kids = [...el.children] as HTMLElement[]
    if (kids.length === 0) return
    const style = getComputedStyle(el)
    const gap = parseFloat(style.columnGap) || 0
    const needed = kids.reduce((sum, kid) => sum + kid.getBoundingClientRect().width, 0) + gap * (kids.length - 1)
    // Fractional, because flexbox wraps on any overflow: a whole-pixel `clientWidth` and half a pixel
    // of slack let the row wrap for a frame before it folded while the hero's column narrowed.
    const frame = outer === el ? style : getComputedStyle(outer)
    const room = outer.getBoundingClientRect().width - parseFloat(frame.paddingLeft) - parseFloat(frame.paddingRight)
    widths.current.set(level, needed)
    if (needed > room + 0.05) {
      if (level < levels) apply(level + 1)
      return
    }
    // Unfold while the level below is unknown (the labels changed) or known to fit.
    const below = widths.current.get(level - 1)
    if (level > 0 && (below === undefined || below <= room + 0.05)) apply(level - 1)
  }, [row, within, enabled, levels, level, key])

  useLayoutEffect(() => check(), [check])

  useLayoutEffect(() => {
    const el = row.current
    if (!el || !enabled) return
    const observer = new ResizeObserver(() => check(true))
    observer.observe(el)
    if (within.current && within.current !== el) observer.observe(within.current)
    for (const kid of el.children) observer.observe(kid)
    return () => observer.disconnect()
  }, [row, within, enabled, check])

  return enabled ? level : 0
}
