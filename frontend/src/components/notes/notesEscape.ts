const TEXT_FIELD = 'textarea, input:not([type="checkbox"]):not([type="radio"])'

export function notesEscapeCloses(event: KeyboardEvent, surface: HTMLElement | null): boolean {
  const target = event.target instanceof HTMLElement ? event.target : null
  const dialog = target?.closest('[role="dialog"]')
  if (dialog && !dialog.closest('.notes-surface') && !surface?.contains(dialog)) return false
  const within = target?.closest('.notes-surface')
  if (within && within !== surface && !surface?.contains(within)) return false
  if (surface && target && surface.contains(target) && target.matches(TEXT_FIELD)) {
    const focusTo = surface.querySelector<HTMLElement>('.notes-close') ?? surface
    focusTo.focus()
    return false
  }
  return !surface?.querySelector('.note-composer[data-dirty]')
}
