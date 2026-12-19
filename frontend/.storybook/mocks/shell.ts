import type { HttpHandler } from 'msw'
import type { Announcements, ProgressSummary } from '../../src/api/hooks'
import type { UpdateStatusDto } from '../../src/api/types'
import { daysAgo, getRoutes, okRoutes, putJson } from './api'
import { inboxHandlers } from './shell/inbox'
import { idleDump } from './shell/wizard'

export const noAnnouncements: Announcements = { language: false, appearance: false }

export const upToDate: UpdateStatusDto = {
  currentVersion: '0.32.0', isDevBuild: false, isDocker: true, updateAvailable: false, latestVersion: '0.32.0',
  releaseUrl: null, releaseNotes: null, checkedAt: daysAgo(0), runtime: 'docker', updateReady: false,
}

export const updateAvailable: UpdateStatusDto = {
  ...upToDate, updateAvailable: true, latestVersion: '0.33.0',
  releaseUrl: 'https://github.com/OrbitMPGH/Maki/releases/tag/v0.33.0',
  releaseNotes: 'Chapter upgrades, offline reading and a refreshed Home.',
}

export const progressSummary: ProgressSummary = {
  enabled: true, showStreaks: true,
  level: { level: 12, xp: 4_620, intoLevel: 310, levelSpan: 660, nextLevelXp: 4_970, progress: 0.47 },
  chaptersRead: 1_284, readingSeconds: 412_000, seriesFinished: 23, daysRead: 186,
  currentStreak: 9, longestStreak: 31, earned: 14, total: 40, recent: [], goals: [],
}

export const shellHandlers: HttpHandler[] = [
  ...inboxHandlers(),
  ...getRoutes({
    '/settings/announcements': noAnnouncements, '/settings/metadata/dump-progress': idleDump,
    '/system/status': { version: '0.32.0' }, '/system/update': upToDate,
    '/progress/summary': progressSummary, '/reader/used': { used: true, kavita: false },
  }),
  ...okRoutes('post', ['/settings/announcements/:key/seen', '/auth/logout']),
  putJson('/settings/ui'),
]
