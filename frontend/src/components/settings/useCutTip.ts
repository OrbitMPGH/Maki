import { useLayoutEffect, useRef } from 'react'

/** Shows `text` in a tooltip while the element is too narrow for it. Works on a field as on plain text. */
export function useCutTip<E extends HTMLElement>(text: string | undefined) {
  const ref = useRef<E>(null)
  useLayoutEffect(() => {
    const el = ref.current
    if (!el) return
    const measure = () => {
      const full = text ?? el.textContent ?? ''
      if (full && el.scrollWidth > el.clientWidth + 1) el.setAttribute('data-tip', full)
      else el.removeAttribute('data-tip')
    }
    measure()
    const observer = new ResizeObserver(measure)
    observer.observe(el)
    return () => observer.disconnect()
  })
  return ref
}
