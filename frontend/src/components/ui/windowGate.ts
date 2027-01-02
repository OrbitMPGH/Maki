import { createContext, use, useEffect } from 'react'
import { useAfterMenu } from './menuSheet'

/** The windows that are open or on their way, the last one on top: one Escape closes only that one. */
export const openWindows: object[] = []

/**
 * For a window that its page mounts already open (`LazyWindow`): the window there holds itself shut for its first
 * commit and again on its way out, so it comes and goes as every other, and gives the keyboard its place back.
 */
export const WindowGate = createContext<{ open: boolean; onShown: () => void; onExited: () => void } | null>(null)

/** Whether a window asked to be open may show, and what it tells its gate once it has gone. */
export function useWindowGate(opened: boolean) {
  const gate = use(WindowGate)
  const shown = useAfterMenu(opened && (gate?.open ?? true))
  useEffect(() => {
    if (shown) gate?.onShown()
  }, [shown, gate])
  return { shown, onExited: gate?.onExited }
}
