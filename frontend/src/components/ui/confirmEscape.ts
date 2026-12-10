/**
 * Escape on an open ConfirmDialog closes that dialog and nothing under it. Mantine listens for Escape
 * on the window, in the capture phase, once per open modal, so a confirm opened from another modal
 * (or a drawer) used to close both. This listener is added before any modal mounts (`main.tsx`
 * imports this module first), so it runs ahead of theirs and can stop the event reaching them.
 *
 * A control that keeps Escape for itself (a Select's dropdown, marked `data-mantine-stop-propagation`)
 * still gets it; Mantine's own listeners skip such a target too.
 */

const open: { close: () => void }[] = []

function onKeyDown(event: KeyboardEvent): void {
  if (event.key !== 'Escape' || event.isComposing || open.length === 0) return
  const target = event.target instanceof Element ? event.target : null
  if (target?.getAttribute('data-mantine-stop-propagation') === 'true') return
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
