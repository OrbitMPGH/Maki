import { useCallback, useLayoutEffect, useRef } from 'react'
import { reduceMotion } from './a11yPrefs'
import { DUR, EASE_MOVE_CSS, pacedMs } from './motion'

/** The mark behind the open place in the sidebar, which glides from one link to the next. `places` names the links there are. */
export function useNavMark(pathname: string, places: string) {
  const list = useRef<HTMLDivElement>(null)
  const mark = useRef<HTMLSpanElement>(null)
  const top = useRef<number | null>(null)

  const place = useCallback((glide: boolean) => {
    const box = list.current
    const el = mark.current
    if (!box || !el) return
    const link = box.querySelector<HTMLElement>('.nav-link[data-active="true"]')
    if (!link) {
      top.current = null
      delete box.dataset.marked
      return
    }
    const next = link.offsetTop
    const from = top.current
    if (link.offsetHeight === 0 || (from === next && el.style.height === `${link.offsetHeight}px`)) return
    top.current = next
    box.dataset.marked = ''
    el.style.top = `${next}px`
    el.style.height = `${link.offsetHeight}px`
    if (!glide || from === null || from === next || reduceMotion()) return
    const now = el.getAnimations().length > 0 ? new DOMMatrixReadOnly(getComputedStyle(el).transform).f : 0
    for (const running of el.getAnimations()) running.cancel()
    el.animate(
      { transform: [`translateY(${from + now - next}px)`, 'none'] },
      { duration: pacedMs(DUR.medium), easing: EASE_MOVE_CSS },
    )
  }, [])

  useLayoutEffect(() => place(true), [place, pathname, places])
  // The links' height follows the window's width and the "Larger buttons" setting.
  useLayoutEffect(() => {
    if (!list.current) return
    const observer = new ResizeObserver(() => place(false))
    observer.observe(list.current)
    return () => observer.disconnect()
  }, [place])
  return { list, mark }
}
