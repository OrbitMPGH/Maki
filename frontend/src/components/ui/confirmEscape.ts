const open: { close: () => void }[] = []

function onKeyDown(event: KeyboardEvent): void {
  if (event.key !== 'Escape' || event.isComposing || open.length === 0) return
  const target = event.target instanceof Element ? event.target : null
  if (target?.getAttribute('data-mantine-stop-propagation') === 'true') return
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

export function openConfirm(close: () => void): () => void {
  const entry = { close }
  open.push(entry)
  return () => {
    const at = open.indexOf(entry)
    if (at >= 0) open.splice(at, 1)
  }
}
