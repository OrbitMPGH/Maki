import { useEffect, useState } from 'react'

/** True while `on` is, and for `ms` after it turns off, so a card can fade out before it unmounts. */
export function useLinger(on: boolean, ms: number): boolean {
  // Arm lingering on the next animation frame so a state that clears synchronously during commit
  // (such as a cached image resolving in a ref callback before paint) never lingers.
  const [held, setHeld] = useState(false)
  useEffect(() => {
    if (on) {
      if (held) return
      const frame = requestAnimationFrame(() => setHeld(true))
      return () => cancelAnimationFrame(frame)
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
