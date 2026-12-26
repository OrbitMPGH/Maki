import { useEffect, useState } from 'react'

/** Under this it is a browser bar coming or going, not a keyboard. */
const SMALLEST = 80

/** How much of the window's bottom the keyboard covers, 0 without one. Listens only while `on`. */
export function useKeyboardInset(on: boolean): number {
  const [inset, setInset] = useState(0)
  useEffect(() => {
    const view = window.visualViewport
    if (!on || !view) return
    const measure = () => {
      // Zoomed in, the visible part is smaller for another reason.
      const covered = view.scale > 1.01 ? 0 : window.innerHeight - view.height - view.offsetTop
      setInset(covered < SMALLEST ? 0 : Math.round(covered))
    }
    measure()
    view.addEventListener('resize', measure)
    view.addEventListener('scroll', measure)
    return () => {
      view.removeEventListener('resize', measure)
      view.removeEventListener('scroll', measure)
      setInset(0)
    }
  }, [on])
  return inset
}
