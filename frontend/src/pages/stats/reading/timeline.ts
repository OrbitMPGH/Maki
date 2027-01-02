import type { ActivityTimelinePoint } from '../../../api/hooks'
import { formatStatsBucket } from '../../../format'
import { daysInRange, type DateRange } from '../StatsRange'

export type TimelineMetric = 'chapters' | 'time'

/** One bar. `key` is the bucket as the server names it, "2026-12-25" or "2026-12", and `bucket` its label. */
export interface TimelineBar {
  key: string
  bucket: string
  Chapters: number
  Hours: number
  /** What `Hours` is rounded from. */
  seconds: number
}

/** To a tenth, but never down to none: a minute of reading is reading too. */
function hoursOf(seconds: number): number {
  const tenths = Math.round((seconds / 3600) * 10) / 10
  return tenths > 0 || seconds <= 0 ? tenths : Math.max(0.01, Math.round((seconds / 3600) * 100) / 100)
}

const pad = (n: number) => String(n).padStart(2, '0')
const dayKey = (d: Date) => `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`

/**
 * Every bucket from the window's start to today (or its end), filled with zeros where nothing
 * happened. The server only returns buckets with events, and a chart of those spaced Oct 13, 19, 23
 * and 24 evenly along its axis. Day buckets mirror ActivityStatsService.TimelineDayBucketMaxDays.
 */
function bucketsFor(range: DateRange, sample: string | undefined): string[] {
  const months = sample ? sample.split('-').length === 2 : daysInRange(range) > 62
  const start = new Date(`${range.from}T00:00:00`)
  const today = new Date()
  const endDate = new Date(`${range.to}T00:00:00`)
  const end = endDate > today ? today : endDate
  const keys: string[] = []
  if (months) {
    for (let d = new Date(start.getFullYear(), start.getMonth(), 1); d <= end; d.setMonth(d.getMonth() + 1)) {
      keys.push(`${d.getFullYear()}-${pad(d.getMonth() + 1)}`)
    }
  } else {
    for (let d = new Date(start); d <= end; d.setDate(d.getDate() + 1)) keys.push(dayKey(d))
  }
  return keys
}

export function timelineBars(range: DateRange, timeline: ActivityTimelinePoint[]): TimelineBar[] {
  const byBucket = new Map(timeline.map((p) => [p.bucket, p]))
  return bucketsFor(range, timeline[0]?.bucket).map((bucket) => {
    const p = byBucket.get(bucket)
    return {
      key: bucket,
      bucket: formatStatsBucket(bucket),
      Chapters: p?.chaptersRead ?? 0,
      Hours: hoursOf(p?.readingSeconds ?? 0),
      seconds: p?.readingSeconds ?? 0,
    }
  })
}

export const timelineIsEmpty = (bars: TimelineBar[], metric: TimelineMetric) =>
  bars.every((p) => (metric === 'time' ? p.Hours === 0 : p.Chapters === 0))
