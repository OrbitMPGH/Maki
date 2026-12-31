import type { Permission } from './auth'
import { useAuth } from '../auth/AuthProvider'
import { useApiQuery } from './apiHelpers'
import { useHubConnected } from './signalr'

export type NeedsYouArea = 'activity' | 'import' | 'requests' | 'health' | 'scrobble'

/** `blocked`: other work waits for it. `waiting`: Maki tries again by itself, so it counts nowhere. */
export type NeedsYouSeverity = 'blocked' | 'attention' | 'waiting'

export type NeedsYouKind =
  | 'download-failed'
  | 'import-waiting'
  | 'downloads-paused'
  | 'disk-full'
  | 'torrent-error'
  | 'drop-folder-pending'
  | 'drop-folder-offline'
  | 'series-request'
  | 'folder-offline'
  | 'disk-low'
  | 'connection-down'
  | 'check-failed'
  | 'series-no-source'
  | 'source-failing'
  | 'file-problem'
  | 'repair-review'
  | 'repair-failed'
  | 'tracker-signed-out'
  | 'tracker-writes-failing'
  | 'tracker-entry-gone'
  | 'tracker-no-match'
  | 'kavita-down'

/** One thing that helps. `open` is a place in the app; the rest are calls, named in the comment with what they take. */
export type NeedsYouAction = { permission: Permission } & (
  | { code: 'open'; args: { path: string } }
  /** POST /queue/{queueItemId}/retry */
  | { code: 'queue.retry'; args: { queueItemId: number } }
  /** POST /queue/retry-failed with the args as body */
  | { code: 'queue.retryFailed'; args: { reason: string; source: string | null } }
  /** POST /queue/remove-failed with the args as body */
  | { code: 'queue.removeFailed'; args: { reason: string; source: string | null } }
  /** GET /queue/{queueItemId}/import-plan, then POST /queue/{queueItemId}/import */
  | { code: 'queue.reviewImport'; args: { queueItemId: number } }
  /** DELETE /queue/pause, with ?source= when there is one */
  | { code: 'queue.resume'; args: { source?: string } }
  /** DELETE /queue/pause/series/{seriesId} */
  | { code: 'queue.resumeSeries'; args: { seriesId: number } }
  /** POST /dropfolder/run */
  | { code: 'dropFolder.run'; args: Record<string, never> }
  /** POST /health/refresh */
  | { code: 'checks.refresh'; args: Record<string, never> }
  /** POST /health/sources/{source}/refresh */
  | { code: 'checks.refreshSource'; args: { source: string } }
  /** POST /health/operations/{operationId}/retry */
  | { code: 'checks.retryOperation'; args: { operationId: number } }
  /** POST /settings/metadata/refresh */
  | { code: 'catalogue.refresh'; args: Record<string, never> }
  /** POST /sourcemapping/automatch with the args as body */
  | { code: 'sources.autoMatch'; args: { seriesIds: number[] } }
  /** GET /scrobble/auth/{service}/start, which answers with the page to sign in on */
  | { code: 'tracker.connect'; args: { service: string } }
  /** POST /scrobble/sync */
  | { code: 'tracker.sync'; args: Record<string, never> }
)

/** `seriesId` is null for a title with no series in the library: a request, or an entry of a tracker's own. */
export interface NeedsYouExample {
  seriesId: number | null
  title: string
  coverUrl: string | null
}

/** One cause, however many things wait for it. Codes and facts only: the wording is this side's. */
export interface NeedsYouEntry {
  id: string
  kind: NeedsYouKind
  area: NeedsYouArea
  severity: NeedsYouSeverity
  /** 0 for an offline folder nothing waits for yet. */
  count: number
  /** Null when the server does not know since when. */
  since: string | null
  /** At most three. */
  examples: NeedsYouExample[]
  /** Differs per kind: a folder's path, a source, a tracker, free bytes, a reason code. */
  facts: Record<string, unknown>
  /** Text the server had stored, such as a source's own error. Not translated. */
  detail: string | null
  /** One or two, the main one first, each checked for this caller. Empty only with `retryAt`. */
  actions: NeedsYouAction[]
  /** Clears by itself: Maki tries again then. Only from `?area=activity`, never in the summary. */
  retryAt?: string | null
}

export interface NeedsYouSummary {
  count: number
  worst: NeedsYouEntry | null
  /** How many of them the Health page lists. Absent from servers older than the field. */
  health?: number
  /** Other work waits for one of those. */
  healthBlocked?: boolean
}

export const NEEDS_YOU_KEY = ['needs-you']

/** Only an admin's socket hears about queue changes, and health, imports and trackers send nothing at all. */
function useNeedsYouPoll(): number {
  const pushed = useAuth().can('Admin')
  const connected = useHubConnected()
  return pushed && connected ? 120_000 : 60_000
}

/** The permissions a kind of entry can take. Someone with none of them never has one. */
const ASKED_FOR: Permission[] = ['ManageDownloadQueue', 'ManageSources', 'UseTrackers', 'Admin']

/** Errors are logged, never shown: what is stuck is an extra on every page that shows it. */
const QUIET = { meta: { silent: true } }

/** Whether anything can ever wait for this person. */
export function useMayNeedYou(): boolean {
  const { me, can } = useAuth()
  return !!me && ASKED_FOR.some((permission) => can(permission))
}

/** How many things wait for this person, and the worst of them. Not asked for someone nothing can wait for. */
export function useNeedsYouSummary() {
  const enabled = useMayNeedYou()
  const refetchInterval = useNeedsYouPoll()
  return useApiQuery<NeedsYouSummary>([...NEEDS_YOU_KEY, 'summary'], '/needs-you/summary', {
    ...QUIET,
    enabled,
    refetchInterval,
  })
}

/** Everything that waits for this person, worst first and then oldest first. */
export function useNeedsYou(area?: NeedsYouArea, enabled = true) {
  const refetchInterval = useNeedsYouPoll()
  return useApiQuery<NeedsYouEntry[]>(
    [...NEEDS_YOU_KEY, 'list', area ?? 'all'],
    area ? `/needs-you?area=${area}` : '/needs-you',
    { ...QUIET, enabled, refetchInterval },
  )
}
