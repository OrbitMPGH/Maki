import { skipSpeculativeFetch, warmChunk } from '../lib/routePreload'

export const loadCommandPalette = () => import('./CommandPalette')

let warmed = false
/** Fetches the palette's chunk once a pointer or focus reaches the search pill. */
export function warmCommandPalette() {
  if (warmed || skipSpeculativeFetch()) return
  warmed = true
  void warmChunk(loadCommandPalette)
}
