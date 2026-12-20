import { useEffect, useState } from 'react'

export function useLinger(on: boolean, ms: number): boolean {
  const [held, setHeld] = useState(on)
  useEffect(() => {
    if (on) { setHeld(true); return }
    if (!held) return
    if (ms <= 0) { setHeld(false); return }
    const timer = setTimeout(() => setHeld(false), ms)
    return () => clearTimeout(timer)
  }, [on, ms, held])
  return on || held
}
