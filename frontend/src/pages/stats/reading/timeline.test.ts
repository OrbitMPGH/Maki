import { expect, it } from 'vitest'
import type { ActivityTimelinePoint } from '../../../api/hooks'
import { timelineBars, timelineIsEmpty } from './timeline'

const range = { from: '2026-10-01', to: '2026-10-03' }
const day = (bucket: string, chaptersRead: number, readingSeconds: number) =>
  ({ bucket, chaptersRead, readingSeconds }) as ActivityTimelinePoint

it('keeps a minute of reading above none, and rounds the rest to a tenth of an hour', () => {
  const bars = timelineBars(range, [day('2026-10-01', 0, 20), day('2026-10-02', 1, 120), day('2026-10-03', 4, 5000)])
  expect(bars.map((bar) => bar.Hours)).toEqual([0.01, 0.03, 1.4])
  expect(timelineIsEmpty(bars.slice(0, 1), 'time')).toBe(false)
})

it('fills the days without reading with none', () => {
  const bars = timelineBars(range, [day('2026-10-02', 1, 120)])
  expect(bars.map((bar) => bar.Hours)).toEqual([0, 0.03, 0])
})
