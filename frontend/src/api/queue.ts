import { msg, t as now } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { chapterLabel, formatTimeSpent } from '../format'
import type { QueueItemDto, QueueOrigin, QueuePauseDto } from './types'
import { upgradeReasonLabel } from './upgrades'

const QUEUE_ORIGINS: QueueOrigin[] = [
  'unknown', 'manual', 'smartdownload', 'monitorrefresh', 'requestapproval', 'healthrepair', 'upgrade',
]

export function queueHold(
  pause: QueuePauseDto | undefined,
  item: Pick<QueueItemDto, 'sourceName' | 'seriesId' | 'rootFolderId'>,
): 'paused' | 'disk' | null {
  if (!pause || item.sourceName === 'torrent') return null
  if (
    pause.all !== null ||
    pause.sources.some((s) => s.sourceName === item.sourceName) ||
    (pause.series ?? []).some((s) => s.seriesId === item.seriesId)
  ) return 'paused'
  return (pause.diskHolds ?? []).some((h) => h.rootFolderId === item.rootFolderId) ? 'disk' : null
}

export const isHeldByPause = (
  pause: QueuePauseDto | undefined,
  item: Pick<QueueItemDto, 'sourceName' | 'seriesId' | 'rootFolderId'>,
): boolean => queueHold(pause, item) !== null

export const isSeriesPaused = (pause: QueuePauseDto | undefined, seriesId: number): boolean =>
  (pause?.series ?? []).some((s) => s.seriesId === seriesId)

export function queueEtaText(seconds: number): string {
  if (seconds < 60) return now`Less than a minute left`
  const span = queueEtaSpan(seconds)
  return now`About ${span} left`
}

export function queueEtaSpan(seconds: number): string {
  if (seconds < 60) return formatTimeSpent(seconds)
  const minutes = seconds / 60
  const step = minutes < 10 ? 1 : minutes < 60 ? 5 : 15
  return formatTimeSpent(Math.max(step, Math.round(minutes / step) * step) * 60)
}

export const queueOriginOrUnknown = (value: string): QueueOrigin =>
  (QUEUE_ORIGINS as string[]).includes(value) ? (value as QueueOrigin) : 'unknown'

// Keep error.download.* keys in sync with locales/en/server.po (checked by check-conventions.mjs).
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

const REASON_GROUP_LABELS: Record<string, MessageDescriptor> = {
  'error.download.rateLimited': msg`Rate limited`,
  'error.torrentImport.copyFailed': msg`Could not import a file`,
  'error.torrentImport.pathNotAccessible': msg`Download path not accessible from Maki`,
  'error.torrentImport.noComicsOfType': msg`No comics found in the completed download`,
  'error.torrentImport.noComicsFound': msg`No comics found in the completed download`,
  'error.upgrades.volumeGuard': msg`Held back for review`,
}

export function queueFailureKeyLabel(key: string, render: (m: MessageDescriptor) => string): string {
  const label = REASON_GROUP_LABELS[key] ?? ERROR_LABELS[key]
  return label ? render(label) : key
}

export function queueItemLabel(item: QueueItemDto): string {
  if (item.releaseTitle) return item.releaseTitle
  if (item.chapterNumber === null) return item.chapterTitle ?? now`One-shot`
  return chapterLabel(item.chapterNumber, item.chapterVolume)
}

export function queueErrorMessage(
  item: QueueItemDto,
  render: (m: MessageDescriptor) => string,
): string | null {
  if (!item.errorKey) return item.errorMessage
  const label = ERROR_LABELS[item.errorKey]
  if (!label) return item.errorMessage
  const values = !item.errorParams
    ? undefined
    : item.errorKey === 'error.upgrades.volumeGuard'
      ? { ...item.errorParams, reason: upgradeReasonLabel(render, String(item.errorParams.reason ?? '')) }
      : item.errorParams
  const reason = values ? render({ ...label, values }) : render(label)
  const detail = item.errorMessage
  return detail ? render({ ...WITH_DETAIL, values: { reason, detail } }) : reason
}

const WITH_DETAIL = msg({
  message: `{reason}: {detail}`,
  comment: `{reason} is one of the download failure reasons above, already translated. {detail} is
    the site's own error text, an HTTP status or a file name, shown as it arrived.`,
})
