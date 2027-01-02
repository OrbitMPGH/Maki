import { useEffect, useState } from 'react'
import { systemReducesMotion } from '../../lib/a11yPrefs'
import { DUR, pacedMs } from '../../lib/motion'

/** When the menu sheet that was closed last has gone from the screen. */
let goneAt = 0

/** A menu sheet starts to go down. Called in the press itself, before what it opens renders. */
export function menuSheetLeaves() {
  // Gone at once: nothing to wait for.
  if (systemReducesMotion()) return
  goneAt = performance.now() + pacedMs(DUR.flight)
}

const leaving = () => performance.now() < goneAt

/** Holds a window that a menu item opens until the menu has gone down, so one follows the other. */
export function useAfterMenu(opened: boolean): boolean {
  const [was, setWas] = useState(opened)
  const [held, setHeld] = useState(() => opened && leaving())
  if (was !== opened) {
    setWas(opened)
    setHeld(opened && leaving())
  }
  useEffect(() => {
    if (!held) return
    const timer = window.setTimeout(() => setHeld(false), Math.max(0, goneAt - performance.now()))
    return () => window.clearTimeout(timer)
  }, [held])
  return opened && !held
}
