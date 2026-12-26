import { useLayoutEffect, useRef, useState, type ReactNode } from 'react'
import { reduceMotion } from '../../lib/a11yPrefs'
import { DUR, EASE_MOVE_CSS, pacedMs } from '../../lib/motion'

/**
 * The body of a row that opens in place. Mounted from the first opening on and then only hidden: Mantine's
 * Collapse takes the effects of a closed body down, and with them its word that something in it is unsaved.
 */
export function SettingsFold({ expanded, id, children }: { expanded: boolean; id: string; children: ReactNode }) {
  const ref = useRef<HTMLDivElement>(null)
  const [mounted, setMounted] = useState(expanded)
  const [shown, setShown] = useState(expanded)
  if (expanded && !(mounted && shown)) {
    setMounted(true)
    setShown(true)
  }
  const was = useRef(expanded)
  const running = useRef<Animation | null>(null)

  useLayoutEffect(() => {
    const el = ref.current
    if (!el || was.current === expanded) return
    was.current = expanded
    const from = running.current ? el.getBoundingClientRect().height : expanded ? 0 : el.offsetHeight
    running.current?.cancel()
    running.current = null
    if (reduceMotion() || typeof el.animate !== 'function') {
      setShown(expanded)
      return
    }
    el.style.overflow = 'clip'
    const move = el.animate([{ height: `${from}px` }, { height: `${expanded ? el.offsetHeight : 0}px` }], {
      duration: pacedMs(DUR.slide),
      easing: EASE_MOVE_CSS,
    })
    running.current = move
    move.onfinish = () => {
      running.current = null
      el.style.overflow = ''
      if (!expanded) {
        // Before the frame that would show the body at its full height again.
        el.hidden = true
        setShown(false)
      }
    }
  }, [expanded])

  useLayoutEffect(() => () => running.current?.cancel(), [])

  return (
    <div ref={ref} id={id} className="settings-fold" hidden={!shown} inert={!expanded}>
      {mounted && children}
    </div>
  )
}
