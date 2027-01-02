import { createContext } from 'react'

/** Told +1 when a composer inside holds unsaved text and -1 when it no longer does, so what holds it can stay. */
export const NoteDraftContext = createContext<((by: 1 | -1) => void) | null>(null)
