import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import type { ConfidenceLevel, RefreshTier, ReleaseOutlookDto } from '../../api/releases'

/** Why the next check is when it is, one line under the outlook. */
export const REFRESH_TIER_TEXT: Record<RefreshTier, MessageDescriptor> = {
  Fixed: msg`Checked every 30 minutes.`,
  Unknown: msg`Checked every 6 hours until it has some release history.`,
  JustReleased: msg`Checked every 30 minutes for a few hours after a new chapter.`,
  Active: msg`Checked every 2 hours while chapters keep coming.`,
  Slowing: msg`Checked every 6 hours after two weeks without a chapter.`,
  Quiet: msg`Checked once a day while it is quiet.`,
  Announced: msg`Checked right after the announced time.`,
}

export const CONFIDENCE_LABEL: Record<ConfidenceLevel, MessageDescriptor> = {
  high: msg`High confidence`,
  medium: msg`Medium confidence`,
  low: msg`Low confidence`,
}

/**
 * A completed series with everything listed. MangaBaka's total can count extras that sources number
 * 10.5, so either the last number or the number of listed chapters may reach it.
 */
export function everythingListed(series: {
  status: string
  totalChapters: number | null
  lastChapterNumber: number | null
  knownChapterCount: number
}): boolean {
  const { status, totalChapters, lastChapterNumber, knownChapterCount } = series
  if (status !== 'Completed' || totalChapters === null) return false
  return Math.max(lastChapterNumber ?? 0, knownChapterCount) >= totalChapters
}

/** A chapter is announced, or its window is open or just closed. The server's `ExpectsMore`. */
export const expectsMore = (outlook: Pick<ReleaseOutlookDto, 'state' | 'announcedAt'>): boolean =>
  outlook.announcedAt !== null || outlook.state === 'Expected' || outlook.state === 'Late'
