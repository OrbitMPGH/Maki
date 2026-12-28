import { describe, expect, it } from 'vitest'
import type { NeedsYouEntry } from '../api/needsYou'
import { downloadCount, stuckDownloads } from './downloadIcon'

const entry = (kind: NeedsYouEntry['kind'], count = 1, patch: Partial<NeedsYouEntry> = {}): NeedsYouEntry => ({
  id: kind,
  kind,
  area: 'activity',
  severity: 'attention',
  count,
  since: null,
  examples: [],
  facts: {},
  detail: null,
  actions: [],
  ...patch,
})

const icon = (...entries: NeedsYouEntry[]) => downloadCount(stuckDownloads(entries))

describe('the count on the download icon', () => {
  it('is empty while nothing is stuck, and before the answer is there', () => {
    expect(icon().count).toBe(0)
    expect(downloadCount(stuckDownloads(undefined)).count).toBe(0)
  })
  it('is amber for a decision and red for failures, which win', () => {
    expect(icon(entry('import-waiting', 1))).toEqual({ count: 1, tone: 'warn' })
    expect(icon(entry('import-waiting', 1), entry('download-failed', 12), entry('download-failed', 2))).toEqual({ count: 14, tone: 'danger' })
    expect(stuckDownloads([entry('import-waiting', 1), entry('download-failed', 14)])).toEqual({ failed: 14, blocked: 0, waiting: 1 })
  })
  it('counts a full disk once, however many wait behind it', () => {
    expect(icon(entry('disk-full', 31))).toEqual({ count: 1, tone: 'danger' })
  })
  it('leaves out a pause, what is tried again by itself, and what is not about downloads', () => {
    expect(
      icon(
        entry('downloads-paused', 12),
        entry('download-failed', 6, { retryAt: '2026-12-28T10:00:00Z' }),
        entry('tracker-signed-out', 1, { area: 'scrobble' }),
      ).count,
    ).toBe(0)
  })
})
