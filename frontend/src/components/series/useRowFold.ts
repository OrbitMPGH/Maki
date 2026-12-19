import { type RefObject, useCallback, useLayoutEffect, useRef, useState } from 'react'
import { flushSync } from 'react-dom'

/**
 * Measures how many fold levels (0..levels) a button row needs to stay on one line,
 * remembering widths per level so resizing never flickers or paints a wrapped frame.
 */
export function useRowFold(row: RefObject<HTMLElement | null>, levels: number, key: string, enabled: boolean): number {
  const [level, setLevel] = useState(0)
  const widths = useRef(new Map<number, number>())
  const lastKey = useRef(key)

  const check = useCallback((sync = false) => {
    const apply = (next: number) => (sync ? flushSync(() => setLevel(next)) : setLevel(next))
    const el = row.current
    if (!el || !enabled) return
    if (lastKey.current !== key) {
      lastKey.current = key
      widths.current.clear()
    }
    const kids = [...el.children] as HTMLElement[]
    if (!kids.length) return
    const style = getComputedStyle(el)
    const gap = parseFloat(style.columnGap) || 0
    const needed = kids.reduce((sum, kid) => sum + kid.getBoundingClientRect().width, 0) + gap * (kids.length - 1)
    const room = el.getBoundingClientRect().width - parseFloat(style.paddingLeft) - parseFloat(style.paddingRight)
    widths.current.set(level, needed)
    if (needed > room + 0.05) {
      if (level < levels) apply(level + 1)
      return
    }
    const below = widths.current.get(level - 1)
    if (level > 0 && (below === undefined || below <= room + 0.05)) apply(level - 1)
  }, [row, enabled, levels, level, key])

  useLayoutEffect(() => check(), [check])
  useLayoutEffect(() => {
    const el = row.current
    if (!el || !enabled) return
    const observer = new ResizeObserver(() => check(true))
    observer.observe(el)
    for (const kid of el.children) observer.observe(kid)
    return () => observer.disconnect()
  }, [row, enabled, check])

  return enabled ? level : 0
}
