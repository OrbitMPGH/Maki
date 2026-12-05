/**
 * What AVIF this browser decodes. Firefox decodes plain AVIF but no grid (a large page stored as tiles,
 * which releases and Maki's own conversion write), so its page URLs carry `avif=nogrid` and the server
 * sends those pages as WebP. A browser with no AVIF at all asks with `avif=none`.
 */
export type AvifSupport = 'full' | 'nogrid' | 'none'

// One 64 px tile as a plain AVIF, and two of them as a 128 by 64 grid laid out as libavif writes it.
const TILE =
  'data:image/avif;base64,AAAAIGZ0eXBhdmlmAAAAAGF2aWZtaWYxbWlhZk1BMUIAAAD5bWV0YQAAAAAAAAAvaGRscgAAAAAAAAAAcGljdAAAAAAAAAAAAAAAAFBpY3R1cmVIYW5kbGVyAAAAAA5waXRtAAAAAAABAAAAHmlsb2MAAAAARAAAAQABAAAAAQAAASEAAAAVAAAAKGlpbmYAAAAAAAEAAAAaaW5mZQIAAAAAAQAAYXYwMUNvbG9yAAAAAGppcHJwAAAAS2lwY28AAAAUaXNwZQAAAAAAAABAAAAAQAAAABBwaXhpAAAAAAMICAgAAAAMYXYxQ4EADAAAAAATY29scm5jbHgAAgACAAIAAAAAF2lwbWEAAAAAAAAAAQABBAECgwQAAAAdbWRhdAoGGBV//aAIMgsf8AAAWAAACgHGgA=='
const GRID =
  'data:image/avif;base64,AAAAHGZ0eXBhdmlmAAAAAG1pZjFhdmlmbWlhZgAAAX9tZXRhAAAAAAAAACFoZGxyAAAAAAAAAABwaWN0AAAAAAAAAAAAAAAAAAAAAA5waXRtAAAAAAABAAAATWlpbmYAAAAAAAMAAAAVaW5mZQIAAAAAAQAAZ3JpZAAAAAAVaW5mZQIAAAEAAgAAYXYwMQAAAAAVaW5mZQIAAAEAAwAAYXYwMQAAAAAcaXJlZgAAAAAAAAAQZGltZwABAAIAAgADAAAAi2lwcnAAAABfaXBjbwAAABRpc3BlAAAAAAAAAIAAAABAAAAAFGlzcGUAAAAAAAAAQAAAAEAAAAAQcGl4aQAAAAADCAgIAAAADGF2MUOBAAwAAAAAE2NvbHJuY2x4AAIAAgACAAAAACRpcG1hAAAAAAAAAAMAAQMBAwUAAgSEAgMFAAMEhAIDBQAAAEBpbG9jAQAAAEQAAAMAAQABAAAAAQAAAAAAAAAIAAIAAAAAAAEAAAGjAAAAFQADAAAAAAABAAABuAAAABUAAAAQaWRhdAAAAAEAgABAAAAAMm1kYXQKBhgVf/2gCDILH/AAAFgAAAoBxoAKBhgVf/2gCDILH/AAAFgAAAoBxoA='

let known: AvifSupport | null = null
let pending: Promise<AvifSupport> | null = null

async function decodesAt(src: string, width: number): Promise<boolean> {
  try {
    const image = new Image()
    image.src = src
    await image.decode()
    return image.naturalWidth === width
  } catch {
    return false
  }
}

async function probe(): Promise<AvifSupport> {
  // Without a DOM (tests, workers) nothing is decoded here, so the server's stored bytes are asked for.
  if (typeof Image === 'undefined' || typeof Image.prototype.decode !== 'function') return 'full'
  if (await decodesAt(GRID, 128)) return 'full'
  return (await decodesAt(TILE, 64)) ? 'nogrid' : 'none'
}

export function avifSupport(): Promise<AvifSupport> {
  pending ??= probe().then((support) => (known = support))
  return pending
}

/** The answer once the probe has settled, or null before that. */
export function avifSupportNow(): AvifSupport | null {
  return known
}

/** The query parameter a page URL carries for this answer, or null when the stored page will do. */
export function avifParam(support: AvifSupport): string | null {
  return support === 'full' ? null : `avif=${support}`
}
