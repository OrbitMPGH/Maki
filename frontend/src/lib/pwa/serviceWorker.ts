import { SW_URL, type PageToWorker } from '../../pwa/contract'

export function pwaSupported(): boolean {
  try { return window.isSecureContext && 'serviceWorker' in navigator && 'caches' in window } catch { return false }
}

export function workerControlsPage(): boolean { return pwaSupported() && navigator.serviceWorker.controller !== null }
let registered = false

export function registerServiceWorker(currentUser: () => number | null | undefined): void {
  if (registered || !pwaSupported()) return
  registered = true
  const container = navigator.serviceWorker
  const repost = () => {
    const userId = currentUser()
    if (userId !== undefined) void postToWorker({ type: 'user', userId })
  }
  container.register(SW_URL, { scope: '/', updateViaCache: 'none' }).catch((err: unknown) => { console.error('Service worker registration failed', err) })
  void container.ready.then(repost)
  container.addEventListener('controllerchange', () => { repost(); void warmBootstrap(currentUser()) })
}

async function warmBootstrap(userId: number | null | undefined): Promise<void> {
  try {
    const res = await fetch('/initialize.json', { cache: 'no-cache' })
    if (!res.ok || userId === null) return
    const { apiRoot } = (await res.json()) as { apiRoot?: unknown }
    if (typeof apiRoot !== 'string') return
    const me = await fetch(`${apiRoot}/auth/me`, { credentials: 'same-origin' })
    await me.body?.cancel()
    if (!me.ok) return
    const headers: Record<string, string> = { 'X-Maki-Language': document.documentElement.lang || 'en' }
    const timeZone = Intl.DateTimeFormat().resolvedOptions().timeZone
    if (timeZone) headers['X-Maki-TimeZone'] = timeZone
    const boot = await fetch(`${apiRoot}/bootstrap`, { credentials: 'same-origin', headers })
    await boot.body?.cancel()
  } catch {
    // Unreachable right now; the next controlled load caches both.
  }
}

export async function postToWorker(message: PageToWorker): Promise<void> {
  if (!registered) return
  try { const registration = await navigator.serviceWorker.ready; registration.active?.postMessage(message) } catch {
    // No worker after all; it reads the session from IDB when it does start.
  }
}
