import { useEffect, useState } from 'react'

/** True while `on` is, and for `ms` after it turns off, so a card can fade out before it unmounts. */
export function useLinger(on: boolean, ms: number): boolean {
  // Start unheld so a condition that clears synchronously during commit (such as a cached image
  // resolving in a ref callback before paint) does not linger an element that was never shown.
  const [held, setHeld] = useState(false)
  useEffect(() => {
    if (on) {
      setHeld(true)
      return
    }
    if (!held) return
    if (ms <= 0) {
      setHeld(false)
      return
    }
    const timer = setTimeout(() => setHeld(false), ms)
    return () => clearTimeout(timer)
  }, [on, ms, held])
  return on || held
}
