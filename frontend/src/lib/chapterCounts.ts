export function obtainedCount(s: { chapterFileCount: number; removedChapterCount?: number }): number { return s.chapterFileCount + (s.removedChapterCount ?? 0) }
