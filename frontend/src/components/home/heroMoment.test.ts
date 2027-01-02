import { describe, expect, it } from 'vitest'
import type { HomeReadingItem } from '../../api/hooks'
import { heroMoment } from './heroMoment'
import { nextUpLists } from './nextUp'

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

describe('nextUpLists', () => {
  const item = (seriesId: number, unreadChapters: number, lastRead: number, arrived: number | null = 90) =>
    ({ seriesId, unreadChapters, page: 0, lastReadAt: at(lastRead), arrivedAt: arrived === null ? null : at(arrived) }) as HomeReadingItem
  const ids = (items: HomeReadingItem[]) => items.map((i) => i.seriesId)

  it('puts the fewest unread first, up to twenty', () => {
    const lists = nextUpLists([item(1, 20, 1), item(2, 21, 2), item(3, 4, 3), item(4, 1, 4)], now)
    expect(ids(lists.near)).toEqual([4, 3, 1])
    expect(ids(lists.all)).toEqual([1, 2, 3, 4])
  })

  it('counts a month without reading, but not a wait for the chapter', () => {
    const lists = nextUpLists([item(1, 9, 29), item(2, 9, 30), item(3, 9, 60, 5), item(4, 9, 60, null)], now)
    expect(ids(lists.left)).toEqual([2, 4])
  })
})
