import {
  IconAlertTriangle,
  IconBan,
  IconBook,
  IconBookmark,
  IconCheck,
  IconCircleCheck,
  IconClock,
  IconClockPause,
  IconDownload,
  IconEye,
  IconEyeCheck,
  IconEyeOff,
  IconFileUnknown,
  IconFileZip,
  IconHourglass,
  IconLink,
  IconLinkOff,
  IconLoader2,
  IconPackage,
  IconPlayerPause,
  IconPlayerPlay,
  IconX,
  type Icon,
} from '../../lib/icons'
import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { obtainedCount } from '../../lib/chapterCounts'

export interface StatusVisual {
  /** A colour token as a CSS value (`var(--ok)`), so a Badge, a `--tone` and a fill all draw the same shade. */
  color: string
  /**
   * A descriptor for the words this app chose, a plain string for a wire value it did not
   * recognise. Render it with `useLabel()` from `i18n-context`, which keeps the untranslated half
   * untranslated: a status Maki has no case for is data, and guessing at it in Polish would be
   * worse than showing what the server actually said.
   */
  label: string | MessageDescriptor
  Icon: Icon
}

/** `vars` for a filled `color="var(--ok)"` Button: autoContrast cannot read a var(), so its label would stay white. */
export const okButtonVars = () => ({ root: { '--button-color': 'var(--ok-on)' } })

const tone = (stem: string) => `var(--${stem})`

/** Token stem for a `StatusVisual.color` (`var(--ok)` gives `ok`), for `var(--x)` / `var(--x-soft)` pairs. */
export function statusToken(color: string): string {
  return /^var\(--([\w-]+)\)$/.exec(color)?.[1] ?? 'neutral'
}

/** The same, as a colour value a Mantine `color` prop takes. */
export function statusColor(color: string): string {
  return `var(--${statusToken(color)})`
}

/** The foreground that sits on a `statusColor` fill; it flips with the theme, a fixed white fails on the dark ones. */
export function statusOnColor(color: string): string {
  return `var(--${statusToken(color)}-on)`
}

/** Publication status of a series (from metadata). */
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

/** Glyphs for the small status discs on posters; anything else falls back to `seriesStatusVisual`'s icon. */
const STATUS_GLYPH: Record<string, Icon> = {
  Ongoing: IconPlayerPlay,
  Completed: IconCheck,
  Hiatus: IconPlayerPause,
  Cancelled: IconX,
}

export function seriesStatusGlyph(status: string): Icon {
  return STATUS_GLYPH[status] ?? seriesStatusVisual(status).Icon
}

/** Content rating (from metadata), least to most explicit. Null when unrefreshed. */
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

/** Download-queue item status. */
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

/**
 * Library-item download activity, derived from a series' queue counts. Only in-flight work gets a
 * badge: an idle series shows nothing, since the progress bar already says complete vs missing.
 * The count is the series' whole outstanding queue, not just the chapters the two download workers
 * happen to hold right now.
 */
export function seriesDownloadStateVisual(s: {
  downloadingCount: number
  queuedCount: number
}): StatusVisual | null {
  const outstanding = s.downloadingCount + s.queuedCount
  if (outstanding === 0) return null
  return s.downloadingCount > 0
    ? { color: tone('info'), label: msg`Downloading ${outstanding}`, Icon: IconDownload }
    : { color: tone('neutral'), label: msg`Queued ${outstanding}`, Icon: IconClock }
}

export interface SeriesProgressVisual {
  /** Denominator the card renders: wanted chapters, falling back to every known chapter. */
  total: number
  /** Nothing wanted, so `total` is the known-chapter fallback and isn't real progress. */
  nothingWanted: boolean
  /** Chapters actually on disk. */
  have: number
  /** `have`, plus the chapters whose file was deleted on purpose. */
  obtained: number
  /** What the read ring counts against: `obtained` less chapters switched off and not read. */
  readable: number
  complete: boolean
  /** Chapters wanted with no file yet, the amber stretch of the bar. 0 on a series nobody monitors. */
  waiting: number
  /** Read ring, 0–100, or null when there is nothing trustworthy to show. */
  readPct: number | null
  /**
   * Downloaded chapters still unread: 0 meaning "all read", null meaning nothing tracks it.
   * The ring alone is easy to miss, so both views spell the same number out in a badge.
   */
  unread: number | null
  /**
   * Chapters read, uncapped: someone reading elsewhere can be past what is on disk. Null when
   * nothing tracks it.
   */
  read: number | null
}

/**
 * Download/read progress for one library item. The grid card and the list row must agree on every
 * one of these (two copies of the arithmetic drift the first time the denominator changes), so
 * this is the single definition both render from.
 *
 * Nothing wanted and nothing downloaded makes the normal total 0, which would render a bare
 * "0/?" next to a Chapters tab listing every known chapter as missing. Fall back to the known
 * count so the card reads "0/207", and mark it so it isn't mistaken for real progress.
 *
 * A chapter whose file was deleted on purpose is not on disk, so `have` and `complete` leave it out.
 * It still counts in the total and toward what has been read, and nothing waits for it.
 *
 * With the server's `progressTotal` (every list and detail row) the total is that: the locked or
 * MangaBaka total, specials in only while the reader keeps them, so Smart mode's top-ups never move
 * it. Rows without it (mutation responses, fixtures) fall back to the wanted total.
 *
 * `readTracking` false blanks the read fields: nothing is tracking reading, so a stale
 * ReadingState row from a Kavita connection that has since been removed can't linger on a card.
 */
export function seriesProgressVisual(
  s: {
    monitored?: boolean
    wantedChapterCount: number
    knownChapterCount: number
    chapterFileCount: number
    removedChapterCount?: number
    readChapterCount: number | null
    progressTotal?: number
    progressHave?: number
    progressReadable?: number | null
    progressRead?: number | null
  },
  readTracking: boolean,
): SeriesProgressVisual {
  const scoped = (s.progressTotal ?? 0) > 0
  const wantedTotal = s.wantedChapterCount || 0
  const total = scoped ? s.progressTotal! : wantedTotal || s.knownChapterCount || 0
  const nothingWanted = !scoped && wantedTotal === 0 && total > 0
  const obtained = scoped ? (s.progressHave ?? 0) : obtainedCount(s)
  const have = Math.max(0, obtained - (s.removedChapterCount ?? 0))
  // Downloaded chapters switched off and not read (specials inside a volume) are not left to read.
  const readable = scoped ? (s.progressReadable ?? obtained) : obtained
  const read = scoped && s.progressRead !== undefined ? s.progressRead : s.readChapterCount
  const tracked = readTracking && read != null && readable > 0
  return {
    total,
    nothingWanted,
    have,
    obtained,
    readable,
    complete: !nothingWanted && total > 0 && have >= total,
    // The total is the wanted chapters plus any that have or had a file, so what is left is wanted.
    waiting: s.monitored && !nothingWanted ? Math.max(0, total - obtained) : 0,
    readPct: tracked ? Math.min(100, (read / readable) * 100) : null,
    unread: tracked ? Math.max(0, readable - read) : null,
    read: tracked ? read : null,
  }
}

/** A download that has finished but is waiting for someone to say how it should be imported. */
export function needsImportReview(status: string): boolean {
  return status === 'AwaitingImport'
}

/**
 * Whether a queue item is still actively working. A download parked for import review is not: it
 * has nothing left to do until a person answers, and counting it as busy leaves every progress
 * indicator in the app spinning on something that will never move on its own.
 */
export function isQueueActive(status: string): boolean {
  return (
    status !== 'Completed' &&
    status !== 'Failed' &&
    status !== 'Cancelled' &&
    status !== 'Waiting' &&
    !needsImportReview(status)
  )
}

export const READING_STATUSES = ['PlanToRead', 'Reading', 'Completed', 'OnHold', 'Dropped'] as const
export type ReadingStatus = (typeof READING_STATUSES)[number]

/** The signed-in user's own reading status on a series. */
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

/** A tracker's reading status for one series, as returned by scrobble sync. */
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

/** A tracker connection's dot/state: connected, set up but not connected, or not set up. */
export function trackerConnectionVisual(connected: boolean, configured: boolean): StatusVisual {
  if (connected) return { color: tone('ok'), label: msg`Connected`, Icon: IconLink }
  if (configured) return { color: tone('danger'), label: msg`Not connected`, Icon: IconLinkOff }
  return { color: tone('neutral'), label: msg`Not set up`, Icon: IconLinkOff }
}

/** A library file's link state against the series' chapters. */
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
