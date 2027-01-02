import { createContext } from 'react'

/**
 * For a window that its page mounts already open (`LazyWindow`): the window there holds itself shut for its first
 * commit and again on its way out, so it comes and goes as every other, and gives the keyboard its place back.
 */
export const WindowGate = createContext<{ open: boolean; onExited: () => void } | null>(null)
