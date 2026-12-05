import { ensureCatalogGroup } from '../i18n'
import { skipSpeculativeFetch, warmChunk } from '../lib/routePreload'

export const loadCommandPalette = () =>
  Promise.all([import('./CommandPalette'), ensureCatalogGroup('settings')]).then(([m]) => m)

let warmed = false
/** Fetches the palette's chunk once a pointer or focus reaches the search pill. */
export function warmCommandPalette() {
  if (warmed || skipSpeculativeFetch()) return
  warmed = true
  void warmChunk(loadCommandPalette)
}
