/**
 * Chapters a series has had: on disk now, plus those whose file Maki deleted on purpose. Read
 * progress is measured against this rather than `chapterFileCount`, since clearing read files must
 * not turn a finished series back into one with chapters left.
 */
export function obtainedCount(s: { chapterFileCount: number; removedChapterCount?: number }): number {
  return s.chapterFileCount + (s.removedChapterCount ?? 0)
}

/**
 * Chapters "Search missing" looks for: wanted, not on disk and not deleted on purpose, whether or
 * not the series is monitored. Below `missingCount` for a series that wants nothing, which counts
 * every listed chapter there and has none to search for.
 */
export function searchableCount(s: {
  wantedChapterCount: number
  chapterFileCount: number
  removedChapterCount?: number
  progressTotal?: number
  progressHave?: number
}): number {
  // The server's own pair leaves out chapters read with Wanted off, which are not searched for.
  return Math.max(0, (s.progressTotal ?? s.wantedChapterCount) - (s.progressHave ?? obtainedCount(s)))
}
