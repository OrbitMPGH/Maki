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
  node.textContent = ''
  window.clearTimeout(pending)
  pending = window.setTimeout(() => { node.textContent = message }, 50)
}
