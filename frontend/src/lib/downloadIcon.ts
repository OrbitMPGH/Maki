import type { NeedsYouEntry } from '../api/needsYou'

export interface StuckDownloads {
  failed: number
  /** A full disk, or a torrent with an error: nothing failed yet, and nothing goes on. */
  blocked: number
  /** Waiting for a decision. */
  waiting: number
}

/**
 * What the download icon counts, from what Needs you holds for this person. A pause isn't in it, that is the icon
 * itself, and neither is what Maki tries again by itself.
 */
export function stuckDownloads(entries: readonly NeedsYouEntry[] | undefined): StuckDownloads {
  const stuck = { failed: 0, blocked: 0, waiting: 0 }
  for (const entry of entries ?? []) {
    if (entry.area !== 'activity' || entry.retryAt) continue
    if (entry.kind === 'download-failed') stuck.failed += entry.count
    else if (entry.kind === 'import-waiting') stuck.waiting += entry.count
    else if (entry.kind === 'torrent-error') stuck.blocked += entry.count
    // Its count is the chapters that wait behind it, and one thing fixes them all.
    else if (entry.kind === 'disk-full') stuck.blocked += 1
  }
  return stuck
}

/** Red wins over amber. Nothing stuck is no count at all. */
export function downloadCount({ failed, blocked, waiting }: StuckDownloads): { count: number; tone: 'danger' | 'warn' } {
  return failed + blocked > 0 ? { count: failed + blocked, tone: 'danger' } : { count: waiting, tone: 'warn' }
}
