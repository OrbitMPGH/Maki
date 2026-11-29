/**
 * One polite live region for the whole app, for changes a screen reader would otherwise miss: a row
 * moved, a count changed, an item removed. Made on first use and kept, because a region inserted
 * together with its text is often not read.
 */
let region: HTMLElement | null = null
let pending: number | undefined

function liveRegion() {
  if (region?.isConnected) return region
  region = document.createElement('div')
  region.setAttribute('role', 'status')
  region.setAttribute('aria-live', 'polite')
  region.setAttribute('aria-atomic', 'true')
  region.className = 'sr-live'
  document.body.appendChild(region)
  return region
}

export function announce(message: string) {
  const node = liveRegion()
  // Cleared first so the same sentence twice in a row is read twice.
  node.textContent = ''
  window.clearTimeout(pending)
  pending = window.setTimeout(() => {
    node.textContent = message
  }, 50)
}
