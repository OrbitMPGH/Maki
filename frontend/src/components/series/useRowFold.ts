import { type RefObject, useCallback, useLayoutEffect, useRef, useState } from 'react'

/**
 * How far a row of buttons has to fold to stay on one line: 0 folds nothing, and each level up folds
 * one more label (the caller decides which). Measured, not set by breakpoints, because the labels
 * change length with the chapter, the count and the language.
 *
 * The width the row needs at each level is remembered from when it was last drawn, so it unfolds
 * only to a level known to fit and never flickers between two. `key` names what the labels say; when
 * it changes the remembered widths are dropped and the row tries to unfold again. Checks run in a
 * layout effect, so a fold settles before the frame is painted.
 */
export function useRowFold(row: RefObject<HTMLElement | null>, levels: number, key: string, enabled: boolean): number {
  const [level, setLevel] = useState(0)
  const widths = useRef(new Map<number, number>())
  const lastKey = useRef(key)

  const check = useCallback(() => {
    const el = row.current
    if (!el || !enabled) return
    if (lastKey.current !== key) {
      lastKey.current = key
      widths.current.clear()
    }
    const kids = [...el.children] as HTMLElement[]
    if (kids.length === 0) return
    const gap = parseFloat(getComputedStyle(el).columnGap) || 0
    const needed = kids.reduce((sum, kid) => sum + kid.getBoundingClientRect().width, 0) + gap * (kids.length - 1)
    const room = el.clientWidth
    widths.current.set(level, needed)
    if (needed > room + 0.5) {
      if (level < levels) setLevel(level + 1)
      return
    }
    // Unfold while the level below is unknown (the labels changed) or known to fit.
    const below = widths.current.get(level - 1)
    if (level > 0 && (below === undefined || below <= room + 0.5)) setLevel(level - 1)
  }, [row, enabled, levels, level, key])

  useLayoutEffect(check, [check])

  useLayoutEffect(() => {
    const el = row.current
    if (!el || !enabled) return
    const observer = new ResizeObserver(check)
    observer.observe(el)
    for (const kid of el.children) observer.observe(kid)
    return () => observer.disconnect()
  }, [row, enabled, check])

  return enabled ? level : 0
}
