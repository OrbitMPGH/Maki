import { t as now, plural } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { QUALITY_TIER_LABELS, upgradeReasonLabel, type QualitySnapshotDto, type UpgradeQueueInfoDto } from '../../api/upgrades'
import type { QueueSeriesDto } from '../../api/queueSeries'
import type { QueueItemDto } from '../../api/types'
import { chapterLabel } from '../../format'

/** "Ch. 148", "Ch. 148: Title", or the chapter's own title/"One-shot" when it has no number. */
export function chapterRowLabel(row: { chapterNumber: number | null; chapterTitle: string | null }): string {
  const { chapterNumber, chapterTitle } = row
  if (chapterNumber === null) return chapterTitle ?? now`One-shot`
  const label = chapterLabel(chapterNumber)
  return chapterTitle ? now`${label}: ${chapterTitle}` : label
}

/**
 * "MangaDex Aggregator 969px (0)": source, tier, width and score, so a same-tier win (moving from
 * one aggregator to a better-scoring one) still reads as a change instead of repeating itself.
 */
export function snapshotLabel(
  renderLabel: (m: MessageDescriptor) => string,
  sourceLabel: (key: string) => string,
  snapshot: QualitySnapshotDto,
): string {
  const tierLabel = renderLabel(QUALITY_TIER_LABELS[snapshot.tier])
  const { medianWidth, score } = snapshot
  const source = snapshot.sourceName ? sourceLabel(snapshot.sourceName) : null
  if (source && medianWidth != null) return now`${source} ${tierLabel} ${medianWidth}px (${score})`
  if (source) return now`${source} ${tierLabel} (${score})`
  if (medianWidth != null) return now`${tierLabel} ${medianWidth}px (${score})`
  return now`${tierLabel} (${score})`
}

/** "MangaDex Aggregator 969px (0) to MangaFire Aggregator 969px (5)". */
export function snapshotTransitionText(
  renderLabel: (m: MessageDescriptor) => string,
  sourceLabel: (key: string) => string,
  before: QualitySnapshotDto,
  after: QualitySnapshotDto,
): string {
  const beforeLabel = snapshotLabel(renderLabel, sourceLabel, before)
  const afterLabel = snapshotLabel(renderLabel, sourceLabel, after)
  return now`${beforeLabel} to ${afterLabel}`
}

/** Same as `snapshotTransitionText`, from the before snapshot and whichever after/predicted one has. */
export function upgradeTransitionLabel(
  renderLabel: (m: MessageDescriptor) => string,
  sourceLabel: (key: string) => string,
  upgrade: UpgradeQueueInfoDto,
): string | null {
  const { before, replacedFiles } = upgrade
  const target = upgrade.after ?? upgrade.predicted
  if (before && target) return snapshotTransitionText(renderLabel, sourceLabel, before, target)
  if (replacedFiles != null) return plural(replacedFiles, { one: 'Replaces # file', other: 'Replaces # files' })
  return null
}

function upgradeReasonText(renderLabel: (m: MessageDescriptor) => string, reason: string | null): string | null {
  if (!reason) return null
  return upgradeReasonLabel(renderLabel, reason)
}

/** "Not an upgrade: <reason>" for a rejected upgrade queue/history row, else null. */
export function upgradeRejectionText(
  renderLabel: (m: MessageDescriptor) => string,
  upgrade: UpgradeQueueInfoDto | null,
): string | null {
  if (!upgrade || upgrade.outcome !== 'rejected') return null
  const reason = upgradeReasonText(renderLabel, upgrade.reason)
  return reason ? now`Not an upgrade: ${reason}` : null
}

export type ActivityTab = 'queue' | 'history' | 'upgrades' | 'upcoming'

/** By chapter where there is one: a row the user puts back has a new id. */
export const queueRowKey = (item: Pick<QueueItemDto, 'id' | 'chapterId'>) =>
  item.chapterId === null ? `queue:row-${item.id}` : `queue:${item.chapterId}`

/**
 * Where the series at `at` goes when it moves by one: the place of the next one it can trade with, or -1. What a
 * running series has left stays before the rest, and one that waits for the download client is passed over.
 */
export function movesTo(order: QueueSeriesDto[], at: number, up: boolean): number {
  if (!order[at]?.movable) return -1
  const step = up ? -1 : 1
  let to = at + step
  while (order[to] && !order[to].movable) to += step
  return order[to]?.running === order[at].running ? to : -1
}

export const queueSeriesKey = (seriesId: number) => `queue-series:${seriesId}`
