import { skipSpeculativeFetch, warmChunk } from '../../lib/routePreload'

export const loadDiscoverDetailModal = () => import('./DiscoverDetailModal')

let warmed = false
/** Fetches the modal's chunk ahead of the first open, so that open is rarely a cold one. */
export function warmDiscoverDetailModal() {
  if (warmed || skipSpeculativeFetch()) return
  warmed = true
  void warmChunk(loadDiscoverDetailModal)
}
