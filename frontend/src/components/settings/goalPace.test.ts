import { i18n } from '@lingui/core'
import { beforeAll, describe, expect, it } from 'vitest'
import type { HeatmapDay } from '../../api/hooks'
import { goalLeft, paceText, readingPace, todayIn } from './goalPace'

beforeAll(() => i18n.loadAndActivate({ locale: 'en', messages: {} }))

const TODAY = '2026-12-30' // a Wednesday
const ago = (days: number, chapters: number, minutes = chapters * 5): HeatmapDay => ({
  date: new Date(Date.parse(`${TODAY}T00:00:00Z`) - days * 86_400_000).toISOString().slice(0, 10),
  chapters,
  seconds: minutes * 60,
})

describe('the pace', () => {
  it('goes by the last 30 days', () => {
    const days = [ago(0, 10), ago(5, 30), ago(29, 20), ago(30, 500)]
    expect(readingPace(days, TODAY, 'Day', 'Chapters')).toBe(2)
    expect(readingPace(days, TODAY, 'Week', 'Chapters')).toBe(14)
    expect(readingPace(days, TODAY, 'Month', 'Chapters')).toBe(60)
    expect(readingPace(days, TODAY, 'Week', 'Minutes')).toBe(70)
  })

  it('goes by the days since the first one while there are fewer', () => {
    expect(readingPace([ago(0, 2), ago(1, 2), ago(9, 6)], TODAY, 'Week', 'Chapters')).toBe(7)
  })

  it('says nothing under three days, or when it comes to nothing', () => {
    expect(readingPace([ago(0, 9), ago(1, 9), ago(40, 9)], TODAY, 'Week', 'Chapters')).toBeNull()
    expect(readingPace([ago(0, 1), ago(1, 1), ago(2, 1), ago(29, 1)], TODAY, 'Day', 'Chapters')).toBeNull()
    // Read, but without a time to it.
    expect(readingPace([ago(0, 1, 0), ago(1, 1, 0), ago(2, 1, 0)], TODAY, 'Week', 'Minutes')).toBeNull()
  })

  it('knows a year only after one, and no finished series', () => {
    const month = [ago(0, 10), ago(5, 10), ago(20, 10)]
    expect(readingPace(month, TODAY, 'Year', 'Chapters')).toBeNull()
    expect(readingPace([...month, ago(300, 70), ago(400, 500)], TODAY, 'Year', 'Chapters')).toBe(100)
    expect(readingPace(month, TODAY, 'Month', 'SeriesFinished')).toBeNull()
  })

  it('reads as a sentence', () => {
    expect(paceText(18, 'Week', 'Chapters')).toBe('You read about 18 chapters a week')
    expect(paceText(1, 'Day', 'Chapters')).toBe('You read about 1 chapter a day')
    expect(paceText(1250, 'Month', 'Minutes')).toBe('You read about 1,250 minutes a month')
  })
})

describe('what is left', () => {
  const week = { period: 'Week', metric: 'Chapters', progress: 14 } as const

  it('divides it by the days until the end, today with them', () => {
    expect(goalLeft(week, 20, '2026-12-28')).toBe('6 to go until Sunday')
    expect(goalLeft(week, 24, '2026-12-30')).toBe('10 to go, 2 a day until Sunday')
    expect(goalLeft(week, 20, '2027-01-01')).toBe('6 to go, 2 a day until Sunday')
  })

  it('says today on the last day, and nothing once it is reached', () => {
    expect(goalLeft(week, 20, '2027-01-03')).toBe('6 to go today')
    expect(goalLeft({ ...week, period: 'Day' }, 20, TODAY)).toBe('6 to go today')
    expect(goalLeft(week, 14, TODAY)).toBeNull()
    expect(goalLeft(week, Number('x'), TODAY)).toBeNull()
  })

  it('names the day a month or a year ends, and does not divide series', () => {
    expect(goalLeft({ ...week, period: 'Month' }, 30, '2027-02-20')).toMatch(/^16 to go, 2 a day until .*28/)
    expect(goalLeft({ ...week, period: 'Year', metric: 'SeriesFinished' }, 500, TODAY)).toMatch(/^486 to go until .*31/)
  })
})

it('takes the day from the zone of the reading day', () => {
  const late = new Date('2026-12-30T23:30:00Z')
  expect(todayIn('UTC', late)).toBe('2026-12-30')
  expect(todayIn('Asia/Tokyo', late)).toBe('2026-12-31')
  expect(todayIn('', late)).toBe('2026-12-30')
  expect(todayIn('Not/AZone', late)).toBe('2026-12-30')
})
