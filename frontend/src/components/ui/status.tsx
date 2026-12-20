import {
  IconAlertTriangle, IconBan, IconBook, IconBookmark, IconCheck, IconCircleCheck, IconClock, IconClockPause, IconDownload, IconEye,
  IconEyeCheck, IconEyeOff, IconFileUnknown, IconFileZip, IconHourglass, IconLink, IconLinkOff, IconLoader2, IconPackage, IconPlayerPause,
  IconPlayerPlay, IconX, type Icon,
} from '../../lib/icons'
import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { obtainedCount } from '../../lib/chapterCounts'

export interface StatusVisual { color: string; label: string | MessageDescriptor; Icon: Icon }
export const okButtonVars = () => ({ root: { '--button-color': 'var(--ok-on)' } })
const tone = (stem: string) => `var(--${stem})`

export function statusToken(color: string): string {
  return /^var\(--([\w-]+)\)$/.exec(color)?.[1] ?? 'neutral'
}

export function statusColor(color: string): string { return `var(--${statusToken(color)})` }

export function statusOnColor(color: string): string { return `var(--${statusToken(color)}-on)` }

export function seriesStatusVisual(status: string): StatusVisual {
  switch (status) {
    case 'Ongoing':
      return { color: tone('info'), label: msg`Ongoing`, Icon: IconPlayerPlay }
    case 'Completed':
      return { color: tone('ok'), label: msg`Completed`, Icon: IconCircleCheck }
    case 'Hiatus':
      return { color: tone('warn'), label: msg`Hiatus`, Icon: IconClockPause }
    case 'Cancelled':
      return { color: tone('danger'), label: msg`Cancelled`, Icon: IconBan }
    default:
      return { color: tone('neutral'), label: status || msg`Unknown`, Icon: IconHourglass }
  }
}
const STATUS_GLYPH: Record<string, Icon> = { Ongoing: IconPlayerPlay, Completed: IconCheck, Hiatus: IconPlayerPause, Cancelled: IconX }

export function seriesStatusGlyph(status: string): Icon { return STATUS_GLYPH[status] ?? seriesStatusVisual(status).Icon }

export function contentRatingVisual(rating: string | null): StatusVisual | null {
  switch (rating) {
    case 'safe':
      return { color: tone('cr-safe'), label: msg`Safe`, Icon: IconEyeCheck }
    case 'suggestive':
      return { color: tone('cr-suggestive'), label: msg`Suggestive`, Icon: IconEye }
    case 'erotica':
      return { color: tone('cr-erotica'), label: msg`Erotica`, Icon: IconEyeOff }
    case 'pornographic':
      return { color: tone('cr-explicit'), label: msg`Pornographic`, Icon: IconAlertTriangle }
    default:
      return null
  }
}

export function queueStatusVisual(status: string): StatusVisual {
  switch (status) {
    case 'Resolving':
      return { color: tone('info'), label: msg`Finding source`, Icon: IconLoader2 }
    case 'Queued':
      return { color: tone('neutral'), label: msg`Queued`, Icon: IconClock }
    case 'FetchingPages':
      return { color: tone('info'), label: msg`Fetching`, Icon: IconLoader2 }
    case 'Downloading':
      return { color: tone('info'), label: msg`Downloading`, Icon: IconDownload }
    case 'Validating':
      return { color: tone('info'), label: msg`Validating`, Icon: IconCheck }
    case 'Packaging':
      return { color: tone('info'), label: msg`Packaging`, Icon: IconFileZip }
    case 'Importing':
      return { color: tone('info'), label: msg`Importing`, Icon: IconPackage }
    case 'AwaitingImport':
      return { color: tone('warn'), label: msg`Needs review`, Icon: IconAlertTriangle }
    case 'Completed':
      return { color: tone('ok'), label: msg`Completed`, Icon: IconCircleCheck }
    case 'Failed':
      return { color: tone('danger'), label: msg`Failed`, Icon: IconAlertTriangle }
    case 'RateLimited':
      return { color: tone('warn'), label: msg`Rate limited`, Icon: IconClockPause }
    case 'Waiting':
      return { color: tone('neutral'), label: msg`Waiting for release`, Icon: IconHourglass }
    case 'Cancelled':
      return { color: tone('neutral'), label: msg`Cancelled`, Icon: IconBan }
    default:
      return { color: tone('neutral'), label: status, Icon: IconHourglass }
  }
}

export function seriesDownloadStateVisual(s:  { downloadingCount: number; queuedCount: number }): StatusVisual | null {
  const outstanding = s.downloadingCount + s.queuedCount
  if (outstanding === 0) return null
  return s.downloadingCount > 0
    ? { color: tone('info'), label: msg`Downloading ${outstanding}`, Icon: IconDownload }
    : { color: tone('neutral'), label: msg`Queued ${outstanding}`, Icon: IconClock }
}
export interface SeriesProgressVisual {
  total: number; nothingWanted: boolean; have: number; readable: number; pct: number; complete: boolean; readPct: number | null;
  unread: number | null; read: number | null;
}

export function seriesProgressVisual(
  s:  {
    wantedChapterCount: number; knownChapterCount: number; chapterFileCount: number; removedChapterCount?: number;
    readChapterCount: number | null; progressTotal?: number; progressHave?: number; progressReadable?: number | null;
    progressRead?: number | null;
  },
  readTracking: boolean,
): SeriesProgressVisual {
  const scoped = (s.progressTotal ?? 0) > 0
  const wantedTotal = s.wantedChapterCount || 0
  const total = scoped ? s.progressTotal! : wantedTotal || s.knownChapterCount || 0
  const nothingWanted = !scoped && wantedTotal === 0 && total > 0
  const have = scoped ? (s.progressHave ?? 0) : obtainedCount(s)
  const readable = scoped ? (s.progressReadable ?? have) : have
  const read = scoped && s.progressRead !== undefined ? s.progressRead : s.readChapterCount
  const tracked = readTracking && read != null && readable > 0
  return {
    total, nothingWanted, have, readable, pct: !nothingWanted && total > 0 ? Math.min(100, (have / total) * 100) : 0, complete: !nothingWanted && total > 0 && have >= total,
    readPct: tracked ? Math.min(100, (read / readable) * 100) : null, unread: tracked ? Math.max(0, readable - read) : null, read: tracked ? read : null,
  }
}

export function needsImportReview(status: string): boolean { return status === 'AwaitingImport' }

export function isQueueActive(status: string): boolean {
  return status !== 'Completed' && status !== 'Failed' && status !== 'Cancelled' && status !== 'Waiting' && !needsImportReview(status)
}
export const READING_STATUSES = ['PlanToRead', 'Reading', 'Completed', 'OnHold', 'Dropped'] as const
export type ReadingStatus = (typeof READING_STATUSES)[number]

export function readingStatusVisual(status: string): StatusVisual {
  switch (status) {
    case 'PlanToRead':
      return { color: tone('neutral'), label: msg`Plan to read`, Icon: IconBookmark }
    case 'Reading':
      return { color: tone('info'), label: msg`Reading`, Icon: IconBook }
    case 'Completed':
      return { color: tone('ok'), label: msg`Completed`, Icon: IconCircleCheck }
    case 'OnHold':
      return { color: tone('warn'), label: msg`On hold`, Icon: IconPlayerPause }
    case 'Dropped':
      return { color: tone('neutral'), label: msg`Dropped`, Icon: IconBan }
    default:
      return { color: tone('neutral'), label: status, Icon: IconHourglass }
  }
}

export function trackerStatusVisual(status: string): StatusVisual {
  switch (status) {
    case 'completed':
      return { color: tone('ok'), label: msg`Completed`, Icon: IconCircleCheck }
    case 'reading':
      return { color: tone('info'), label: msg`Reading`, Icon: IconPlayerPlay }
    case 'plan_to_read':
      return { color: tone('neutral'), label: msg`Plan to read`, Icon: IconClock }
    case 'paused':
      return { color: tone('warn'), label: msg`On hold`, Icon: IconPlayerPause }
    case 'dropped':
      return { color: tone('neutral'), label: msg`Dropped`, Icon: IconBan }
    case 'other':
      return { color: tone('neutral'), label: msg`Other list`, Icon: IconHourglass }
    default:
      return { color: tone('neutral'), label: status || msg`Listed`, Icon: IconHourglass }
  }
}

export function trackerConnectionVisual(connected: boolean, configured: boolean): StatusVisual {
  if (connected) return { color: tone('ok'), label: msg`Connected`, Icon: IconLink }
  if (configured) return { color: tone('danger'), label: msg`Not connected`, Icon: IconLinkOff }
  return { color: tone('neutral'), label: msg`Not set up`, Icon: IconLinkOff }
}

export function fileStatusVisual(status: string): StatusVisual {
  switch (status) {
    case 'linked':
      return { color: tone('ok'), label: msg`Linked`, Icon: IconLink }
    case 'unlinked':
      return { color: tone('warn'), label: msg`Not linked`, Icon: IconLinkOff }
    case 'missing':
      return { color: tone('warn'), label: msg`File missing`, Icon: IconFileUnknown }
    default:
      return { color: tone('warn'), label: msg`Unrecognized`, Icon: IconFileUnknown }
  }
}
