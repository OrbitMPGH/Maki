import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { calendarRange, resolveRange } from '../StatsRange'
import { quietKind, widerRanges } from './quietWindow'

beforeEach(() => {
  vi.useFakeTimers()
  vi.setSystemTime(new Date(2026, 11, 30, 12))
})
afterEach(() => vi.useRealTimers())

const rangeOf = (preset: Parameters<typeof resolveRange>[0]) => resolveRange(preset, 2026, null, 2024)

describe('quietKind', () => {
  it('goes by the length of the window', () => {
    expect(quietKind('30d', rangeOf('30d'))).toBe('month')
    expect(quietKind('90d', rangeOf('90d'))).toBe('stretch')
    expect(quietKind('12m', rangeOf('12m'))).toBe('year')
    expect(quietKind('year', calendarRange(2026, 2))).toBe('month')
    expect(quietKind('all', rangeOf('all'))).toBe('all')
  })
  it('does not call a month quiet on its second day', () => {
    expect(quietKind('month', { from: '2026-12-01', to: '2026-12-02' }, '2026-12-02')).toBe('begun')
    expect(quietKind('year', calendarRange(2026, 12), '2026-12-02')).toBe('begun')
    expect(quietKind('30d', { from: '2026-11-03', to: '2026-12-02' }, '2026-12-02')).toBe('month')
  })
})

describe('widerRanges', () => {
  const presets = (...args: Parameters<typeof widerRanges>) => widerRanges(...args).map((r) => r.preset)

  it('goes from the nearest to all time', () => {
    expect(presets('30d', rangeOf('30d'), 2024)).toEqual(['90d', '12m', 'all'])
    expect(presets('12m', rangeOf('12m'), 2024)).toEqual(['all'])
    expect(presets('all', rangeOf('all'), 2024)).toEqual([])
  })
  it('offers the year of a month', () => {
    const [first] = widerRanges('year', calendarRange(2025, 3), 2024)
    expect(first).toMatchObject({ preset: 'year', year: 2025, range: { from: '2025-01-01', to: '2025-12-31' } })
  })
  it('leaves out one that reaches no further', () => {
    // All time starts this January, so it is shorter than the last 12 months.
    expect(presets('12m', rangeOf('12m'), 2026)).toEqual([])
  })
})
