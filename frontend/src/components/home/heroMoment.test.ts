import { describe, expect, it } from 'vitest'
import { heroMoment } from './heroMoment'

const now = Date.parse('2026-12-25T12:00:00Z')
const at = (daysAgo: number) => new Date(now - daysAgo * 86_400_000).toISOString()

describe('heroMoment', () => {
  it('is a resume inside a chapter, however long ago', () => {
    expect(heroMoment({ page: 4, lastReadAt: at(60), arrivedAt: at(1) }, now)).toBe('resume')
  })

  it('is new only when the chapter arrived after the last read', () => {
    expect(heroMoment({ page: 0, lastReadAt: at(3), arrivedAt: at(1) }, now)).toBe('new')
    expect(heroMoment({ page: 0, lastReadAt: at(3), arrivedAt: at(5) }, now)).toBe('next')
    expect(heroMoment({ page: 0, lastReadAt: at(3), arrivedAt: null }, now)).toBe('next')
  })

  it('is a return after a month, unless the wait was for the chapter', () => {
    expect(heroMoment({ page: 0, lastReadAt: at(29), arrivedAt: at(90) }, now)).toBe('next')
    expect(heroMoment({ page: 0, lastReadAt: at(30), arrivedAt: at(90) }, now)).toBe('away')
    expect(heroMoment({ page: 0, lastReadAt: at(40), arrivedAt: at(2) }, now)).toBe('new')
  })
})
