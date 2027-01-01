import { i18n } from '@lingui/core'
import { beforeAll, describe, expect, it } from 'vitest'
import type { SeriesDto } from '../../api/types'
import type { HomeReadingItem } from '../../api/hooks'
import { bestRow, otherTitle, seriesRow } from './seriesRows'

const series = (displayTitle: string, ...altTitleNames: string[]) =>
  ({ title: displayTitle, displayTitle, originalTitle: null, altTitleNames }) as unknown as SeriesDto

describe('otherTitle', () => {
  const ogami = series("Ogami-san Can't Keep It In", 'Oogami-san, Dadamore desu.', 'Ogami Returns')

  it('is the one that fits best, not the first with the letters in it', () => {
    expect(otherTitle(ogami, 're')).toBe('Ogami Returns')
    expect(otherTitle(ogami, 'dada')).toBe('Oogami-san, Dadamore desu.')
  })

  it('is nothing while the shown title matches', () => {
    expect(otherTitle(ogami, 'keep')).toBeNull()
    expect(otherTitle(ogami, 'kep')).toBeNull()
  })

  it('says which title a typo was matched with', () => {
    expect(otherTitle(ogami, 'dadamoer')).toBe('Oogami-san, Dadamore desu.')
    expect(otherTitle(ogami, 'ogamy-san')).toBeNull()
  })
})

const counted = (total: number, read: number) =>
  ({ ...series('Kubo'), id: 7, chapterFileCount: total, readChapterCount: read }) as unknown as SeriesDto
const reading = { seriesId: 7, chapterId: 53, chapterLabel: 'Ch.53', page: 4, pageCount: 12, unreadChapters: 9 } as unknown as HomeReadingItem

describe('what Enter does on a series', () => {
  beforeAll(() => i18n.loadAndActivate({ locale: 'en', messages: {} }))

  it('opens it, with reading as the second button and on Ctrl Enter', () => {
    const row = bestRow(counted(60, 52), reading, null, { chapterId: 53, label: 'Ch.53', page: 4, pageCount: 12 }, () => {})
    expect(row.parts.map((part) => part.id)).toEqual(['open', 'read', 'chapters'])
    expect(row.parts[0]).toMatchObject({ does: 'series', press: { to: '/series/7' } })
    expect(row.ctrl).toMatchObject({ does: 'read', press: { to: '/read/53' } })
  })

  it('offers no reading where nothing is left', () => {
    const row = bestRow(counted(60, 60), undefined, null, null, () => {})
    expect(row.parts.map((part) => part.id)).toEqual(['open', 'chapters'])
    expect(row.ctrl).toBeUndefined()
  })

  it('reads the other series of the list on Ctrl Enter too', () => {
    const asked: number[] = []
    const row = seriesRow(counted(60, 10), undefined, null, (of) => asked.push(of.id))
    expect(row.parts[0]).toMatchObject({ does: 'series' })
    if (row.ctrl && 'act' in row.ctrl.press) row.ctrl.press.act()
    expect(asked).toEqual([7])
    expect(seriesRow(counted(60, 60), undefined, null, () => {}).ctrl).toBeUndefined()
  })
})
