import { jpegXlAccept } from '../../lib/enhance/jpegXl'

/**
 * Page images the reader holds in memory as object URLs, so a turn to a page in the window (ahead,
 * behind, or the next chapter's first pages) never goes back to the browser's caches. Safari over
 * HTTPS sends every image request through the service worker and reused little of what the preload
 * had fetched, so turns there waited on the server even for the page just read.
 *
 * Least recently used first in `entries`, capped by bytes. Everything is dropped once no reader is
 * mounted, apart from pages a warm-up still pins (`pinPage`, `lib/warmChapter.ts`).
 */

/** Scaled by the device's reported memory where the browser reports it; Safari does not, and keeps the top cap. */
function blobCap(): number {
  const memory = (navigator as Navigator & { deviceMemory?: number }).deviceMemory
  const mb = memory === undefined ? 96 : memory <= 2 ? 32 : memory <= 4 ? 64 : 96
  return mb * 1024 * 1024
}

const MAX_BYTES = blobCap()

interface Entry {
  objectUrl: string | null
  bytes: number
  pending: Promise<string | null>
  /** Warm-ups that keep the page while no reader is mounted. */
  pins: Set<symbol>
}

const entries = new Map<string, Entry>()
let totalBytes = 0
let users = 0

function touch(src: string, entry: Entry) {
  entries.delete(src)
  entries.set(src, entry)
}

function drop(src: string, entry: Entry) {
  entries.delete(src)
  if (!entry.objectUrl) return
  URL.revokeObjectURL(entry.objectUrl)
  totalBytes -= entry.bytes
}

function trim() {
  for (const [src, entry] of entries) {
    if (totalBytes <= MAX_BYTES) return
    if (entry.objectUrl) drop(src, entry)
  }
}

/** The in-memory copy of a page, if it has arrived. */
export function heldPageUrl(src: string): string | undefined {
  const entry = entries.get(src)
  if (!entry?.objectUrl) return undefined
  touch(src, entry)
  return entry.objectUrl
}

/**
 * Fetches a page into memory once. Resolves to its object URL, or null when the fetch failed, in
 * which case the page loads from its own URL as before.
 */
export function holdPage(src: string): Promise<string | null> {
  const known = entries.get(src)
  if (known) {
    touch(src, known)
    return known.pending
  }
  const entry: Entry = { objectUrl: null, bytes: 0, pending: Promise.resolve(null), pins: new Set() }
  entry.pending = jpegXlAccept()
    .then((headers) => fetch(src, { credentials: 'same-origin', headers }))
    .then((res) => (res.ok && res.headers.get('content-type')?.startsWith('image/') ? res.blob() : null))
    .then((blob) => {
      // A page bigger than the whole cap would be trimmed straight away; it loads from its own URL.
      if (!blob || blob.size > MAX_BYTES || entries.get(src) !== entry) {
        if (entries.get(src) === entry) entries.delete(src)
        return null
      }
      entry.objectUrl = URL.createObjectURL(blob)
      entry.bytes = blob.size
      totalBytes += blob.size
      trim()
      return entry.objectUrl
    })
    .catch(() => {
      if (entries.get(src) === entry) entries.delete(src)
      return null
    })
  entries.set(src, entry)
  return entry.pending
}

/**
 * Fetches a page for a reader that is not open yet. It stays in memory until the returned release, or
 * until a reader mounts and takes it over. The memory cap still counts it.
 */
export function pinPage(src: string): () => void {
  void holdPage(src)
  const entry = entries.get(src)
  if (!entry) return () => {}
  const pin = Symbol()
  entry.pins.add(pin)
  return () => {
    if (entry.pins.delete(pin) && entry.pins.size === 0 && users === 0 && entries.get(src) === entry) drop(src, entry)
  }
}

/**
 * Counts a mounted reader; the returned release drops every held page once the last one leaves. A
 * mounting reader takes over what was pinned for it, so those pages go with it too.
 */
export function retainHeldPages(): () => void {
  users++
  for (const entry of entries.values()) entry.pins.clear()
  return () => {
    users--
    if (users > 0) return
    for (const [src, entry] of entries) if (entry.pins.size === 0) drop(src, entry)
  }
}
