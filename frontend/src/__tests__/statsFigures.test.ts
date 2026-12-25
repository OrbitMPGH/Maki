import { describe, expect, it } from 'vitest'
import { axisTicks, labelEvery } from '../pages/stats/chartAxis'
import { quietOrder } from '../pages/stats/useDropQuietSeries'
import { daysSoFar } from '../pages/stats/StatsRange'

describe('axisTicks', () => {
  it('ends on the next step above the tallest bar', () => {
    expect(axisTicks(33, true)).toEqual([0, 10, 20, 30, 40])
    expect(axisTicks(279, true)).toEqual([0, 100, 200, 300])
    expect(axisTicks(1284, true)).toEqual([0, 500, 1000, 1500])
  })

  it('ends on the bar itself when that is a step', () => {
    expect(axisTicks(40, true).at(-1)).toBe(40)
    expect(axisTicks(100, true).at(-1)).toBe(100)
  })

  it('gives counts whole steps and at least four of them', () => {
    expect(axisTicks(0, true)).toEqual([0, 1, 2, 3, 4])
    expect(axisTicks(1, true)).toEqual([0, 1, 2, 3, 4])
    expect(axisTicks(7, true)).toEqual([0, 2, 4, 6, 8])
  })

  it('splits hours below one without rounding noise', () => {
    expect(axisTicks(0.3, false)).toEqual([0, 0.1, 0.2, 0.3])
    expect(axisTicks(1.4, false)).toEqual([0, 0.5, 1, 1.5])
  })

  it('never leaves a bar above the axis or draws more than five steps', () => {
    for (let max = 1; max <= 3000; max++) {
      const ticks = axisTicks(max, true)
      expect(ticks.at(-1)).toBeGreaterThanOrEqual(max)
      expect(ticks.length).toBeLessThanOrEqual(6)
    }
  })
})

describe('labelEvery', () => {
  it('writes half as many dates on a phone', () => {
    expect(labelEvery(30, 900)).toBe(4)
    expect(labelEvery(30, 340)).toBe(8)
    expect(labelEvery(5, 900)).toBe(1)
  })
})

describe('daysSoFar', () => {
  it('counts to today in a period that is still running', () => {
    expect(daysSoFar({ from: '2026-01-01', to: '2026-12-31' }, '2026-03-01')).toBe(60)
    expect(daysSoFar({ from: '2026-12-01', to: '2026-12-31' }, '2026-12-25')).toBe(25)
  })

  it('counts the whole of a period that is over', () => {
    expect(daysSoFar({ from: '2025-01-01', to: '2025-12-31' }, '2026-03-01')).toBe(365)
  })
})

describe('quietOrder', () => {
  const item = (seriesId: number, lastReadAt: string | null) => ({
    seriesId, title: `Series ${seriesId}`, coverUrl: null, value: '', measure: 0.2, lastReadAt,
  })

  it('puts the one left longest first and leaves out what was just dropped', () => {
    const items = [item(1, '2026-11-20T08:00:00Z'), item(2, '2026-09-01T08:00:00Z'), item(3, '2026-10-01T08:00:00Z')]
    expect(quietOrder(items, new Set([3])).map((i) => i.seriesId)).toEqual([2, 1])
  })
})
