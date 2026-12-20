import { ensureCatalogGroup } from '../../i18n'
import { skipSpeculativeFetch, warmChunk } from '../../lib/routePreload'

export const loadDiscoverDetailModal = () => Promise.all([import('./DiscoverDetailModal'), ensureCatalogGroup('glossary').catch(() => {})]).then(([m]) => m)
let warmed = false
export function warmDiscoverDetailModal() {
  if (warmed || skipSpeculativeFetch()) return
  warmed = true
  void warmChunk(loadDiscoverDetailModal)
}
