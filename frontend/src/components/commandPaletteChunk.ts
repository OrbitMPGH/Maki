import { ensureCatalogGroup } from '../i18n'
import { skipSpeculativeFetch, warmChunk } from '../lib/routePreload'

export const loadCommandPalette = () =>
  Promise.all([import('./palette/CommandPalette'), ensureCatalogGroup('settings')]).then(([m]) => m)

let warmed = false
/** Fetches the palette's chunk once a pointer or focus reaches the search pill. */
export function warmCommandPalette() {
  if (warmed || skipSpeculativeFetch()) return
  warmed = true
  void warmChunk(loadCommandPalette)
}

const OPEN_WITH = 'maki:open-palette'

/** Opens the palette with these words already in it. */
export function openPaletteWith(words: string) {
  document.dispatchEvent(new CustomEvent(OPEN_WITH, { detail: words }))
}

/** For whoever holds the palette. Returns the undo. */
export function onPaletteAsked(open: (words: string) => void): () => void {
  const listener = (event: Event) => open((event as CustomEvent<string>).detail)
  document.addEventListener(OPEN_WITH, listener)
  return () => document.removeEventListener(OPEN_WITH, listener)
}
