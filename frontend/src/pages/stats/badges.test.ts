import { beforeAll, describe, expect, it } from 'vitest'
import { i18n } from '@lingui/core'
import type { Achievement } from '../../api/hooks'
import { badgeAmount, badgeDay, badgeRing, closestBadges, newestFirst, onOneDay, toNextTier } from './badges'

beforeAll(() => i18n.loadAndActivate({ locale: 'en', messages: {} }))

const badge = (a: Partial<Achievement>): Achievement => ({
  key: 'reader',
  name: a.key ?? 'Reader',
  description: '',
  track: 'Reader',
  icon: 'book',
  graded: true,
  hidden: false,
  tier: 0,
  tierName: null,
  value: 0,
  nextThreshold: null,
  tiers: [10, 50, 250, 750],
  unlockedAt: null,
  unlockId: null,
  tierNames: ['Bronze', 'Silver', 'Gold', 'Platinum'],
  ...a,
})

const keys = (list: Achievement[]) => list.map((a) => a.key)

describe('badges', () => {
  it('puts the ones nearest to their next tier first, counted from the tier they have', () => {
    const list = [
      badge({ key: 'far', tier: 3, value: 260, nextThreshold: 750 }),
      badge({ key: 'near', tier: 3, value: 740, nextThreshold: 750 }),
      badge({ key: 'untouched', nextThreshold: 10 }),
      badge({ key: 'top', tier: 4, value: 900 }),
      badge({ key: 'one-off', graded: false, value: 7, nextThreshold: 8, tiers: [8] }),
      badge({ key: 'half', value: 5, nextThreshold: 10 }),
    ]
    expect(keys(closestBadges(list, 3))).toEqual(['near', 'half', 'far'])
    expect(keys(closestBadges(list, 1))).toEqual(['near'])
  })

  it('shows what somebody has newest first', () => {
    const list = [
      badge({ key: 'old', tier: 1, unlockedAt: '2026-10-01T10:00:00Z' }),
      badge({ key: 'none' }),
      badge({ key: 'just-now', tier: 1 }),
      badge({ key: 'new', tier: 1, unlockedAt: '2026-12-01T10:00:00Z' }),
    ]
    expect(keys(newestFirst(list))).toEqual(['just-now', 'new', 'old'])
  })

  it('takes more than half on one day for a count made in one go', () => {
    const [a, b, c] = ['2026-08-07T12:00:00Z', '2026-08-09T12:00:00Z', '2026-08-11T12:00:00Z']
    expect(onOneDay([a, a, b, null])).toBe(true)
    expect(onOneDay([a, a, b, c])).toBe(false)
    expect(onOneDay([a])).toBe(false)
    expect(onOneDay([null, undefined])).toBe(false)
  })

  it('leaves the day out when only the month is known', () => {
    expect(badgeDay('2025-08-07T12:00:00Z', true)).not.toContain('7')
    expect(badgeDay('2025-08-07T12:00:00Z', false)).toContain('7')
  })

  it('says what is missing in words', () => {
    expect(toNextTier(badge({ tier: 3, value: 675, nextThreshold: 750 }))).toBe('75 chapters to Platinum')
    expect(toNextTier(badge({ key: 'explorer', value: 9, nextThreshold: 10 }))).toBe('1 genre to Bronze')
    expect(toNextTier(badge({ key: 'marathoner', tier: 1, value: 3600, nextThreshold: 10800 }))).toBe('2h to Silver')
    expect(toNextTier(badge({ tier: 4, value: 900 }))).toBeNull()
    expect(toNextTier(badge({ graded: false, nextThreshold: 1, tierNames: null }))).toBeNull()
    expect(badgeAmount({ key: 'something-new' }, 1200)).toBe('1,200')
  })

  it('draws a ring as long as its bar, and a full one at the top', () => {
    expect(badgeRing(badge({ value: 675, nextThreshold: 750 }))).toBeCloseTo(0.9)
    expect(badgeRing(badge({ tier: 4, value: 900 }))).toBe(1)
  })
})
