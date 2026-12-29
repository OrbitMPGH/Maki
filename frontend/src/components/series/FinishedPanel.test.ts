import { expect, it } from 'vitest'
import { daysBetween } from './FinishedPanel'

const span = (from: Date, to: Date) => ({ startedAt: from.toISOString(), finishedAt: to.toISOString() })

it('counts by the calendar, whatever the hour', () => {
  expect(daysBetween(span(new Date(2026, 9, 17, 23, 50), new Date(2026, 10, 6, 0, 10)))).toBe(20)
})

it('calls a series read in one day one day', () => {
  expect(daysBetween(span(new Date(2026, 9, 17, 9), new Date(2026, 9, 17, 22)))).toBe(1)
})
