import { i18n } from '@lingui/core'
import { msg, plural, t as now } from '@lingui/core/macro'
import { chapterLabel, formatDateTime, formatTime, formatTimeSpent } from '../format'
import type { MessageDescriptor } from '@lingui/core'
import type { QueueRangeDto } from './queueSeries'
import type { QueueFailureGroupDto, QueueItemDto, QueueOrigin, QueuePauseDto, QueueSummaryDto } from './types'
import { upgradeReasonLabel } from './upgrades'

const QUEUE_ORIGINS: QueueOrigin[] = [
  'unknown',
  'manual',
  'smartdownload',
  'monitorrefresh',
  'requestapproval',
  'healthrepair',
  'upgrade',
]

/**
 * Why a scraper row waiting in the queue is held back, when it is held rather than wrong: `paused`
 * for a pause on everything, its source or its series, `disk` while its root folder is low on space.
 */
export function queueHold(
  pause: QueuePauseDto | undefined,
  item: Pick<QueueItemDto, 'sourceName' | 'seriesId' | 'rootFolderId'>,
): 'paused' | 'disk' | null {
  if (!pause || item.sourceName === 'torrent') return null
  if (
    pause.all !== null ||
    pause.sources.some((s) => s.sourceName === item.sourceName) ||
    (pause.series ?? []).some((s) => s.seriesId === item.seriesId)
  ) {
    return 'paused'
  }
  if ((pause.diskHolds ?? []).some((h) => h.rootFolderId === item.rootFolderId)) return 'disk'
  return null
}

/**
 * Rows being worked on right now. The summary's `active` also holds the ones still waiting their
 * turn, which are counted as queued wherever both numbers show.
 */
export function queueDownloading(summary: QueueSummaryDto | undefined): number {
  return Math.max(0, (summary?.active ?? 0) - (summary?.queued ?? 0))
}

/** Whether this series' own pause is on, as opposed to one on everything or on a source. */
export function isSeriesPaused(pause: QueuePauseDto | undefined, seriesId: number): boolean {
  return (pause?.series ?? []).some((s) => s.seriesId === seriesId)
}

/**
 * "About 40m left". Rounded harder the further out it is, because the estimate is rough and a
 * figure to the minute two hours out would claim more than it knows.
 */
export function queueEtaText(seconds: number): string {
  if (seconds < 60) return now`Less than a minute left`
  const span = queueEtaSpan(seconds)
  return now`About ${span} left`
}

/** The rounded span alone, "40m" or "2h 15m", for a figure that is already labelled as time left. */
export function queueEtaSpan(seconds: number): string {
  if (seconds < 60) return formatTimeSpent(seconds)
  const minutes = seconds / 60
  const step = minutes < 10 ? 1 : minutes < 60 ? 5 : 15
  return formatTimeSpent(Math.max(step, Math.round(minutes / step) * step) * 60)
}

/** "14:00" for a time later today, the date and time for anything further out. */
export function untilText(until: string): string {
  const date = new Date(until)
  return date.toDateString() === new Date().toDateString() ? formatTime(date) : formatDateTime(date)
}

/** A newer server can send an origin this build has no case for; treat it as 'unknown' rather than crash. */
export function queueOriginOrUnknown(value: string): QueueOrigin {
  return (QUEUE_ORIGINS as string[]).includes(value) ? (value as QueueOrigin) : 'unknown'
}

/**
 * What a queue row says, worded here rather than by the server.
 *
 * A queue update is broadcast over SignalR to every connected client at once, and those clients do
 * not share a language, so the server sends the parts and each client puts them together. That is
 * the same call the plan makes for chapter labels and failure reasons alike, and it is why
 * `QueueItemDto` carries `chapterNumber`, `errorKey` and the rest instead of two sentences.
 */

/**
 * Reasons Maki itself worded, keyed by the `error.download.*` name the server stores on the row.
 *
 * Descriptors, not strings: this table is built once when the module loads, and a rendered string
 * would be stuck in whichever language was active then. Rendered at the call site instead.
 *
 * The same English also lives in `locales/en/server.po` under these same keys, and both copies are
 * live: the queue row is worded here, while the failure notification and the inbox entry are worded
 * on the server, where the row is a `select` inside a longer sentence. Two catalogues are two
 * Weblate components, so the duplicate costs a translator one extra entry and nothing else. Change
 * one and change the other.
 */
const ERROR_LABELS: Record<string, MessageDescriptor> = {
  'error.download.noPages': msg`The source returned no pages`,
  'error.download.approvedSourceNoPages': msg`The approved source no longer has these pages`,
  'error.download.noMoreSources': msg`Every source failed for this chapter`,
  'error.download.unexpected': msg`Something went wrong, Maki will try again`,
  'error.download.rateLimited': msg({
    message: `Rate limited by {source}, waiting before the next try`,
    comment: `{source} is a site name (MangaDex, Weeb Central) and is never translated. The row
      shows when the next attempt is as its own field, so it is not repeated here.`,
  }),
  'error.download.earlyAccess': msg({
    message: `Still early access on {source}, Maki will check again later`,
    comment: `{source} is a site name and is never translated.`,
  }),
  'error.download.resolveTimedOut': msg`Took too long to find a source`,
  'error.download.repairNeedsReview': msg`This repair needs a source chosen by hand`,
  'error.download.chapterGone': msg`That chapter no longer exists`,
  'error.download.noChapterToResolve': msg`This queue item has no chapter to find a source for`,
  'error.download.importRejected': msg`Import rejected, the library was left as it was`,
  'error.download.torrentMissing': msg`The torrent never appeared in the download client`,
  'error.download.torrentHeldElsewhere': msg({
    message: `The torrent is in the download client, but another download for {series} owns it`,
    comment: `{series} is a series title and is never translated. It may be this row's own series, when an older download of it holds the torrent.`,
  }),
  'error.download.upgradeTargetGone': msg`The file this upgrade was meant to replace is gone`,
  'error.download.upgradeMoveFailed': msg`The old file could not be moved aside for the upgrade`,
  'error.download.pickedSourceUnavailable': msg`The source you picked could not provide this chapter`,
  'error.download.rootFolderUnavailable': msg`The library folder is not available, check that its drive or share is mounted`,
  'error.download.torrentRemoved': msg`The torrent is no longer in the download client`,
  'error.download.torrentStalled': msg`The torrent made no progress within the stall limit`,
  'error.download.torrentNoPeers': msg`No seeds or peers connected to the torrent within the stall limit`,
  'error.download.torrentClientError': msg`The download client reports an error on this torrent`,
  'error.download.noEnabledMapping': msg`This series has no enabled sources`,
  'error.download.healthReviewActive': msg`A health review is active for this series`,
  'error.download.challengeNotSolved': msg`The source needs FlareSolverr to get past its anti-bot check (Settings → Downloads)`,
  'error.download.sourceRejected': msg`The source refused the request`,
  'error.download.ghostChapter': msg`The source answered every page it was asked for with the same error page, so it likely lists a placeholder`,
  'error.download.sourceError': msg`The source answered with an error`,
  'error.download.sourceNeedsPurchase': msg`The source wants a login or a purchase for this chapter`,
  'error.download.directContentsDiffer': msg`The file holds different chapters than the source showed. Check it before importing.`,
  'error.download.directContentsAmbiguous': msg`The chapter numbers inside this file don't match this series. Check it before importing.`,
  'error.download.volumeContentsDiffer': msg`The volume holds different chapters than the source showed, so they are downloaded one by one.`,
  'error.release.directUnavailable': msg`The source of this release is disabled, unlinked or not signed in.`,
  'error.release.directGone': msg`The source no longer has this release.`,
  'error.release.directChanged': msg`The source replaced this file since you chose it. Search again to grab the new one.`,
  'error.download.network': msg`Could not reach the source`,
  'error.download.proxy': msg`The source's proxy could not be reached or refused the request`,
  'error.download.disk': msg`Could not write the chapter to disk`,
  'error.download.invalidPage': msg`A page the source sent is not a readable image`,
  'error.download.notListed': msg`No source has this chapter right now`,
  'error.download.itemTimedOut': msg`Gave up after the download time limit`,
  'error.download.repairSourceGone': msg`The approved repair source is no longer available, request a new replacement`,
  'error.download.repairNotAccepting': msg`The repair is no longer accepting candidates`,
  'error.torrentImport.copyFailed': msg({
    message: `Could not import {file}`,
    comment: `{file} is a file name and is never translated. The error text follows it, untranslated.`,
  }),
  'error.torrentImport.notInClient': msg`The download is no longer in the download client`,
  'error.torrentImport.pathNotAccessible': msg({
    message: `Download path not accessible from Maki: {path}`,
    comment: `{path} is a filesystem path and is never translated.`,
  }),
  'error.torrentImport.noComicsEmpty': msg`No comics found in the completed download (it is empty)`,
  'error.torrentImport.noComicsOfType': msg({
    message: `No comics found in the completed download (found {census})`,
    comment: `{census} lists the most common file types that were there with their counts, such as "2 .pdf, 1 .txt". The extensions are never translated.`,
  }),
  'error.torrentImport.noComicsFound': msg({
    message: `No comics found in the completed download ({detail})`,
    comment: `{detail} is a summary of the folder's contents and is not translated.`,
  }),
  'error.torrentImport.noRootFolder': msg`Series has no root folder`,
  'error.torrentImport.seriesChanged': msg`The series was deleted or moved while this download was being imported, so nothing was imported`,
  'error.upgrades.volumeGuard': msg`Held back for review, {file}: {reason}`,
}

/**
 * Wording for a reason picked from a list of failed rows. The rows' own wording is for one row and
 * fills in its parameters (a source, a file); a group has no single value for them.
 */
const REASON_GROUP_LABELS: Record<string, MessageDescriptor> = {
  'error.download.rateLimited': msg`Rate limited`,
  'error.download.earlyAccess': msg`Still early access`,
  'error.download.torrentHeldElsewhere': msg`Another download owns the torrent`,
  'error.torrentImport.copyFailed': msg`Could not import a file`,
  'error.torrentImport.pathNotAccessible': msg`Download path not accessible from Maki`,
  'error.torrentImport.noComicsOfType': msg`No comics found in the completed download`,
  'error.torrentImport.noComicsFound': msg`No comics found in the completed download`,
  'error.upgrades.volumeGuard': msg`Held back for review`,
}

/** A failure key as a short label for a filter list. A key this build has no wording for shows as itself. */
export function queueFailureKeyLabel(key: string, render: (m: MessageDescriptor) => string): string {
  const label = REASON_GROUP_LABELS[key] ?? ERROR_LABELS[key]
  return label ? render(label) : key
}

/**
 * How far a row is: "12/40" pages of a chapter, "37%" of a release, whose size is not in pages. Null before it
 * has started.
 */
export function queueProgressText(item: QueueItemDto): string | null {
  if (item.pagesTotal <= 0) return null
  if (item.releaseTitle === null) return `${item.pagesDone}/${item.pagesTotal}`
  return i18n.number(item.pagesDone / item.pagesTotal, { style: 'percent', maximumFractionDigits: 0 })
}

/** "In place of 5 chapters" for a volume Maki took on its own, or null. */
export function queueCoversText(item: QueueItemDto): string | null {
  return queueInPlaceOfText(item.coveredChapterIds?.length ?? 0)
}

/** "In place of 5 chapters", or null for none. */
export function queueInPlaceOfText(count: number): string | null {
  return count === 0 ? null : plural(count, { one: 'In place of # chapter', other: 'In place of # chapters' })
}

/** "Ch. 42–129", "Ch. 1–4, 7, 9.5" or, with some left out, "Ch. 1–4, 7 and more". Null without a numbered chapter. */
export function queueRangesText(ranges: readonly QueueRangeDto[], more: number): string | null {
  if (ranges.length === 0) return null
  const chapters = ranges.map(({ from, to }) => (from === to ? String(from) : `${from}–${to}`)).join(', ')
  return more > 0 ? now`Ch. ${chapters} and more` : now`Ch. ${chapters}`
}

/** What a series has in the queue or had finished: its volumes or chapters, or what names the only thing there is. */
export function queueRunText(run: {
  ranges: readonly QueueRangeDto[]
  moreRanges: number
  chapters: number
  chapterTitle: string | null
  releases?: number
  releaseTitle: string | null
  volumes?: readonly QueueRangeDto[]
}): string {
  if (run.volumes?.length) {
    const range = run.volumes.map(({ from, to }) => (from === to ? String(from) : `${from}–${to}`)).join(', ')
    return now`Vol. ${range}`
  }
  const ranges = queueRangesText(run.ranges, run.moreRanges)
  if (ranges) return ranges
  if (run.chapters === 0 && run.releaseTitle) return run.releaseTitle
  if (run.chapters === 0) return plural(run.releases ?? 1, { one: '# release', other: '# releases' })
  return run.chapterTitle ?? now`One-shot`
}

/**
 * What names a row: the release title for a torrent grab, the chapter's own title for a one-shot,
 * otherwise the volume and chapter numbers.
 *
 * Numbers arrive as strings and are not reformatted. They are identifiers, and a chapter written
 * "12,5" would no longer match the one on disk.
 */
export function queueItemLabel(item: QueueItemDto): string {
  if (item.releaseTitle) return item.releaseTitle
  if (item.chapterNumber === null) return item.chapterTitle ?? now`One-shot`
  const chapter = item.chapterNumber
  return chapterLabel(chapter, item.chapterVolume)
}

/**
 * Why the row stopped, or null when it has not.
 *
 * A row with no `errorKey` carries text Maki did not write: a scraper's or a torrent client's own
 * words, or English from before the queue was keyed. Both are shown as they arrived, because
 * translating somebody else's error would mean parsing it first.
 */
export function queueErrorMessage(
  item: Pick<QueueItemDto, 'errorKey' | 'errorParams' | 'errorMessage'>,
  render: (m: MessageDescriptor) => string,
): string | null {
  if (!item.errorKey) return item.errorMessage
  const label = ERROR_LABELS[item.errorKey]
  // A key this build has no case for: newer server, older page. Its own English is on the row only
  // when it was never keyed, so there is nothing better to show than nothing.
  if (!label) return item.errorMessage
  let reason: string
  if (!item.errorParams) {
    reason = render(label)
  } else {
    const values =
      item.errorKey === 'error.upgrades.volumeGuard'
        ? { ...item.errorParams, reason: upgradeReasonLabel(render, String(item.errorParams.reason ?? '')) }
        : item.errorParams
    reason = render({ ...label, values })
  }
  const detail = item.errorMessage
  return detail ? render({ ...WITH_DETAIL, values: { reason, detail } }) : reason
}

/** A keyed reason followed by what the source or the error itself said, which is never translated. */
const WITH_DETAIL = msg({
  message: `{reason}: {detail}`,
  comment: `{reason} is one of the download failure reasons above, already translated. {detail} is
    the site's own error text, an HTTP status or a file name, shown as it arrived.`,
})

export const TORRENT_SOURCE = 'torrent'

/** The failures to remove. Left empty, a field means every one. */
export interface FailedFilter {
  reason: string | null
  source: string | null
}

export const matchesFailure = (group: QueueFailureGroupDto, { reason, source }: FailedFilter) =>
  (reason === null || group.reasonKey === reason) && (source === null || group.sourceName === source)
