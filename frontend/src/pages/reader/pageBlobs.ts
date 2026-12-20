import { jpegXlAccept } from '../../lib/enhance/jpegXl'

function blobCap(): number {
  const memory = (navigator as Navigator & { deviceMemory?: number }).deviceMemory
  const mb = memory === undefined ? 96 : memory <= 2 ? 32 : memory <= 4 ? 64 : 96
  return mb * 1024 * 1024
}
const MAX_BYTES = blobCap()
interface Entry { objectUrl: string | null; bytes: number; pending: Promise<string | null> }
const entries = new Map<string, Entry>()
let totalBytes = 0
let users = 0

function touch(src: string, entry: Entry) { entries.delete(src); entries.set(src, entry) }

function trim() {
  for (const [src, entry] of entries) {
    if (totalBytes <= MAX_BYTES) return
    if (!entry.objectUrl) continue
    URL.revokeObjectURL(entry.objectUrl)
    totalBytes -= entry.bytes
    entries.delete(src)
  }
}

export function heldPageUrl(src: string): string | undefined {
  const entry = entries.get(src)
  if (!entry?.objectUrl) return undefined
  touch(src, entry)
  return entry.objectUrl
}

export function holdPage(src: string): Promise<string | null> {
  const known = entries.get(src)
  if (known) { touch(src, known); return known.pending }
  const entry: Entry = { objectUrl: null, bytes: 0, pending: Promise.resolve(null) }
  entry.pending = jpegXlAccept() .then((headers) => fetch(src, { credentials: 'same-origin', headers }))
    .then((res) => (res.ok && res.headers.get('content-type')?.startsWith('image/') ? res.blob() : null))
    .then((blob) => {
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

export function retainHeldPages(): () => void {
  users++
  return () => {
    users--
    if (users > 0) return
    for (const entry of entries.values()) if (entry.objectUrl) URL.revokeObjectURL(entry.objectUrl)
    entries.clear()
    totalBytes = 0
  }
}
