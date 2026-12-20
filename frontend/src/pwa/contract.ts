export const SW_URL = '/sw.js'
export const CHANNEL_NAME = 'maki-pwa'
export const OFFLINE_HEADER = 'X-Maki-Offline'
export const QUEUED_HEADER = 'X-Maki-Queued'
export const REPLAY_HEADER = 'X-Maki-Replay'
export const OFFLINE_CODE = 'offline.unavailable'
export const MAX_REPORT_SECONDS = 900
export const SHELL_CACHE_PREFIX = 'maki-shell-'
export const cacheNames = {
  shell: (buildId: string) => `${SHELL_CACHE_PREFIX}${buildId}`, assets: 'maki-assets', meta: 'maki-meta', data: (userId: number) => `maki-u${userId}-data`,
  covers: (userId: number) => `maki-u${userId}-covers`, chapters: (userId: number) => `maki-u${userId}-chapters`,
} as const
export type PageToWorker =
  | { type: 'user'; userId: number | null }
  | { type: 'purge-browse'; userId: number }
  | { type: 'purge-user'; userId: number }
export type WorkerToPage = { type: 'queued'; chapterId: number }
export type OfflineChapterState = 'saving' | 'saved' | 'stale' | 'error'
export interface OfflineChapter {
  userId: number; chapterId: number; seriesId: number; pageVersion: string; pageCount: number; bytes: number; savedAt: string;
  reason: 'manual' | 'auto'; state: OfflineChapterState;
}
export type ProgressRowState = 'pending' | 'sending'
export interface ProgressRow {
  id?: number; userId: number; chapterId: number; seriesId: number; pageIndex: number; pageOffset?: number; completed: boolean;
  held?: boolean; seconds: number; clientTime: string; opId: string; mergeable: boolean; state: ProgressRowState; attempts?: number;
}
export type QueuedProgress = ProgressRow & { id: number }
export interface ProgressWrite {
  userId: number; chapterId: number; seriesId: number; pageIndex: number; pageOffset?: number; completed: boolean; held?: boolean;
  seconds: number; clientTime: string;
}
