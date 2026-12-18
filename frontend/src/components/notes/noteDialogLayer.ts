import { createContext, useContext } from 'react'

/**
 * Where a note's delete confirmation opens. The reader's notes sit at its overlay z-index, so the
 * dialog has to go above them, and a host `Popover` would read a click in the dialog as a click
 * outside and close, taking the dialog with it. A host that needs either says so here.
 */
export interface NoteDialogLayer {
  zIndex?: number
  /** Told when a dialog opens or closes, so a host popover can stay open under it. */
  onDialogChange?: (open: boolean) => void
}

export const NoteDialogLayerContext = createContext<NoteDialogLayer>({})

export const useNoteDialogLayer = () => useContext(NoteDialogLayerContext)
