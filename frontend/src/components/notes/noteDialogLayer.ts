import { createContext, useContext } from 'react'

export interface NoteDialogLayer { zIndex?: number; onDialogChange?: (open: boolean) => void }
export const NoteDialogLayerContext = createContext<NoteDialogLayer>({})
export const useNoteDialogLayer = () => useContext(NoteDialogLayerContext)
