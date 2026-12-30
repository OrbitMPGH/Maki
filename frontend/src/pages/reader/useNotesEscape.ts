import { useEffect } from 'react'
import { notesEscapeCloses } from '../../components/notes/notesEscape'

/**
 * Escape closes the open notes. Captured so it runs before the reader's own Escape, which leaves for
 * the series page. The shortcut sheet sits above the notes and takes Escape first, so it is not
 * `active` then. In a text field Escape only leaves the field, and a composer holding unsaved text
 * keeps the panel open. `close` has to be the same function between draws.
 */
export function useNotesEscape(active: boolean, close: () => void) {
  useEffect(() => {
    if (!active) return
    const onEscape = (event: KeyboardEvent) => {
      if (event.key !== 'Escape' || event.isComposing) return
      event.preventDefault()
      const panel = document.querySelector<HTMLElement>('.notes-dropdown-fixed, .notes-drawer')
      if (!notesEscapeCloses(event, panel)) return
      close()
    }
    window.addEventListener('keydown', onEscape, true)
    return () => window.removeEventListener('keydown', onEscape, true)
  }, [active, close])
}
