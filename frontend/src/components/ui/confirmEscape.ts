/**
 * Escape on an open ConfirmDialog closes that dialog and nothing under it. Mantine listens for Escape
 * on the window, in the capture phase, once per open modal, so a confirm opened from another modal
 * (or a drawer) used to close both. This listener is added before any modal mounts (`main.tsx`
 * imports this module first), so it runs ahead of theirs and can stop the event reaching them.
 *
 * A control that keeps Escape for itself (a Select's dropdown, marked `data-mantine-stop-propagation`)
 * still gets it; Mantine's own listeners skip such a target too. So does a non-confirm dialog that
 * holds focus above the confirm, such as the command palette.
 *
 * What lies over a window comes before it: the tip on the focused control (TipLayer), which is asked here, and a
 * panel opened from the window.
 */

const open: { close: () => void }[] = []

let closeFocusTip: () => boolean = () => false
/** `close` answers whether the focused control had a tip to close. Returns its removal. */
export function tipTakesEscape(close: () => boolean): () => void {
  closeFocusTip = close
  return () => {
    if (closeFocusTip === close) closeFocusTip = () => false
  }
}

/** The panel (a Popover) that stands open over `within`, by the button it was opened from. */
export function openPanel(within: Element | null): HTMLElement | null {
  const opener = within?.querySelector('[aria-haspopup="dialog"][aria-expanded="true"][aria-controls]')
  const panel = opener && document.getElementById(opener.getAttribute('aria-controls')!)
  return panel?.matches('.mantine-Popover-dropdown') ? panel : null
}

/** Closes a panel the way its own Escape does, for when the focus is still on the button. */
export const escapePanel = (panel: HTMLElement) =>
  panel.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', code: 'Escape', bubbles: true, cancelable: true }))

function onKeyDown(event: KeyboardEvent): void {
  if (event.key !== 'Escape' || event.isComposing) return
  if (closeFocusTip()) {
    event.stopImmediatePropagation()
    return
  }
  if (open.length === 0) return
  const target = event.target instanceof Element ? event.target : null
  if (target?.getAttribute('data-mantine-stop-propagation') === 'true') return
  // Escape belongs to the dialog that holds focus. When that is another dialog opened over the
  // confirm (the command palette, say), it is left to close that one.
  const dialog = target?.closest('[role="dialog"]')
  if (dialog && !dialog.querySelector('.confirm-title')) return
  event.stopImmediatePropagation()
  open[open.length - 1].close()
}

let installed = false

function install(): void {
  if (installed || typeof window === 'undefined') return
  installed = true
  window.addEventListener('keydown', onKeyDown, { capture: true })
}

install()

/** Registers an open confirm; the returned function unregisters it. The last one opened closes first. */
export function openConfirm(close: () => void): () => void {
  const entry = { close }
  open.push(entry)
  return () => {
    const at = open.indexOf(entry)
    if (at >= 0) open.splice(at, 1)
  }
}
