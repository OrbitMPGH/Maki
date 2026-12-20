import { useEffect, useRef, useState } from 'react'

export const CURSOR_IDLE_MS = 2500

export function useIdleCursor(suspended: boolean, delay = CURSOR_IDLE_MS): boolean {
  const [idle, setIdle] = useState(false)
  const moved = useRef(false)
  const timer = useRef<ReturnType<typeof setTimeout> | undefined>(undefined)
  useEffect(() => {
    clearTimeout(timer.current)
    if (suspended) { setIdle(false); return }
    const arm = () => { clearTimeout(timer.current); timer.current = setTimeout(() => setIdle(true), delay) }
    if (moved.current) arm()
    const onMove = (event: PointerEvent) => {
      if (event.pointerType !== 'mouse') return
      if (moved.current && event.movementX === 0 && event.movementY === 0 && event.type === 'pointermove') return
      moved.current = true
      setIdle(false)
      arm()
    }
    window.addEventListener('pointermove', onMove)
    window.addEventListener('pointerdown', onMove)
    return () => { window.removeEventListener('pointermove', onMove); window.removeEventListener('pointerdown', onMove); clearTimeout(timer.current) }
  }, [suspended, delay])
  return idle && !suspended
}
