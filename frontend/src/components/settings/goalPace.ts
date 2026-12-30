import { plural, t } from '@lingui/core/macro'
import type { HeatmapDay, ReadingGoal } from '../../api/hooks'
import { formatRecentDate, weekdayName } from '../../format'

type Period = ReadingGoal['period']
type Metric = ReadingGoal['metric']

const PACE_DAYS = 30
/** On fewer days than this it is no pace yet. */
const FEWEST_DAYS = 3
const DAYS_IN: Record<Period, number> = { Day: 1, Week: 7, Month: 30, Year: 365 }

const DAY_MS = 86_400_000
const dayNumber = (date: string) => Date.parse(`${date.slice(0, 10)}T00:00:00Z`) / DAY_MS
const dateOf = (day: number) => new Date(day * DAY_MS)

/** Today as `YYYY-MM-DD` where the reading day of the goals ends, which is not always this browser's. */
export function todayIn(timeZone: string, now = new Date()): string {
  const format = (zone: string) => {
    const parts = new Intl.DateTimeFormat('en-US', { timeZone: zone, year: 'numeric', month: '2-digit', day: '2-digit' }).formatToParts(now)
    const part = (type: string) => parts.find((p) => p.type === type)!.value
    return `${part('year')}-${part('month')}-${part('day')}`
  }
  try {
    return format(timeZone || 'UTC')
  } catch {
    // A zone this browser doesn't know.
    return format('UTC')
  }
}

/** Minutes are measured, so more than a few of them are no exact number. */
function rounded(value: number, metric: Metric): number {
  const step = metric === 'Chapters' || value < 20 ? 1 : value < 120 ? 5 : 10
  return Math.round(value / step) * step
}

/**
 * What is read in one such period, going by the last 30 days, or by the days since the first one. A year is only
 * said when there is one to look back on, and is then what was read in it. Null where nothing true can be said,
 * finished series among it: the days don't have those.
 */
export function readingPace(days: HeatmapDay[], today: string, period: Period, metric: Metric): number | null {
  if (metric === 'SeriesFinished') return null
  const end = dayNumber(today)
  const amounts = days
    .map((d) => ({ ago: end - dayNumber(d.date), amount: metric === 'Chapters' ? d.chapters : d.seconds / 60 }))
    .filter((d) => d.ago >= 0 && d.amount > 0)
  const recent = amounts.filter((d) => d.ago < PACE_DAYS)
  if (recent.length < FEWEST_DAYS) return null
  const since = Math.max(...amounts.map((d) => d.ago)) + 1
  const sum = (list: typeof amounts) => list.reduce((total, d) => total + d.amount, 0)
  if (period === 'Year' && since < DAYS_IN.Year) return null
  const pace =
    period === 'Year'
      ? sum(amounts.filter((d) => d.ago < DAYS_IN.Year))
      : (sum(recent) / Math.min(PACE_DAYS, since)) * DAYS_IN[period]
  return rounded(pace, metric) || null
}

export function paceText(pace: number, period: Period, metric: Metric): string {
  if (metric === 'Chapters') {
    switch (period) {
      case 'Day':
        return plural(pace, { one: 'You read about # chapter a day', other: 'You read about # chapters a day' })
      case 'Week':
        return plural(pace, { one: 'You read about # chapter a week', other: 'You read about # chapters a week' })
      case 'Month':
        return plural(pace, { one: 'You read about # chapter a month', other: 'You read about # chapters a month' })
      default:
        return plural(pace, { one: 'You read about # chapter a year', other: 'You read about # chapters a year' })
    }
  }
  switch (period) {
    case 'Day':
      return plural(pace, { one: 'You read about # minute a day', other: 'You read about # minutes a day' })
    case 'Week':
      return plural(pace, { one: 'You read about # minute a week', other: 'You read about # minutes a week' })
    case 'Month':
      return plural(pace, { one: 'You read about # minute a month', other: 'You read about # minutes a month' })
    default:
      return plural(pace, { one: 'You read about # minute a year', other: 'You read about # minutes a year' })
  }
}

/** The last day of the period `today` is in. A week begins on Monday, as the server counts it. */
function lastDay(today: string, period: Period): number {
  const day = dayNumber(today)
  const date = dateOf(day)
  switch (period) {
    case 'Day':
      return day
    case 'Week':
      return day + ((7 - date.getUTCDay()) % 7)
    case 'Month':
      return Date.UTC(date.getUTCFullYear(), date.getUTCMonth() + 1, 0) / DAY_MS
    default:
      return Date.UTC(date.getUTCFullYear(), 11, 31) / DAY_MS
  }
}

/** What is left of a goal and how much that is a day: "6 to go, 2 a day until Sunday". Null once it is reached. */
export function goalLeft(goal: Pick<ReadingGoal, 'period' | 'metric' | 'progress'>, target: number, today: string): string | null {
  const left = Math.ceil(target - goal.progress)
  if (!(left > 0)) return null
  const last = lastDay(today, goal.period)
  const days = last - dayNumber(today) + 1
  if (days === 1) return plural(left, { one: '# to go today', other: '# to go today' })
  const end = dateOf(last)
  const until =
    goal.period === 'Week' ? weekdayName(6) : formatRecentDate(new Date(end.getUTCFullYear(), end.getUTCMonth(), end.getUTCDate()))
  // Fewer than one a day is no plan for a day, and neither is a part of a series.
  if (goal.metric === 'SeriesFinished' || left < days) {
    return plural(left, { one: `# to go until ${until}`, other: `# to go until ${until}` })
  }
  const daily = Math.ceil(left / days)
  return t({
    message: `${plural(left, { one: '# to go', other: '# to go' })}, ${plural(daily, { one: '# a day', other: '# a day' })} until ${until}`,
    comment: 'What is left of a reading goal: "6 to go, 2 a day until Sunday"',
  })
}
